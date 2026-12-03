// -----------------------------------------------------------------------------
// File: RouterJobExecutor.cs
//
// Description:
// Executes one dispatched router job: window/abort checks, credential resolve,
// connect/login trying each credential set in order (with transient JobRetry), device info, pre-flight, compatibility
// assessment, upgrade workflow, disconnect, and terminal outcome mapping via the
// scheduler completer. Owns Conn₀ disposal; upgrade-stage reconnects are not retried here.
//
// -----------------------------------------------------------------------------

using System.Diagnostics;
using Microsoft.Extensions.Options;
using MikrotikWorker.Assessment;
using MikrotikWorker.Configuration;
using MikrotikWorker.Logging;
using MikrotikWorker.MikroTik;
using MikrotikWorker.Upgrade;
using tik4net;

namespace MikrotikWorker.Scheduling;

/// <summary>
/// Connect, pre-flight, compatibility assessment, optional v6 upgrade, and disconnect for one router job.
/// </summary>
internal sealed class RouterJobExecutor(
    IMikrotikConnectionFactory connectionFactory,
    IMikrotikDeviceInfoReader deviceInfoReader,
    IRouterCredentialResolver credentialResolver,
    IDeviceCompatibilityAssessor compatibilityAssessor,
    IRouterOsV6UpgradeExecutor upgradeExecutor,
    IOptions<MikroTikOptions> mikroTikOptions,
    IRouterOsV7TargetProvider v7TargetProvider,
    IOptions<FirmwareUpgradeOptions> upgradeOptions,
    TimeProvider timeProvider,
    ILogger<RouterJobExecutor> logger,
    DeviceLogWriter? deviceLogWriter = null,
    DeviceLogIdentityRegistry? deviceLogIdentityRegistry = null)
{
    /// <summary>
    /// Runs the full per-router workflow for <paramref name="workItem"/> and reports terminal/requeue
    /// outcomes through <paramref name="completer"/>. Never leaves a dispatched job without a callback
    /// on the happy/error paths handled here.
    /// </summary>
    /// <param name="workItem">Job plus opaque scheduler entry token.</param>
    /// <param name="completer">Scheduler completion/retry callbacks.</param>
    /// <param name="cancellationToken">Worker/host cancellation.</param>
    public async Task ExecuteAsync(
        RouterJobWorkItem workItem,
        IRouterJobExecutionCompleter completer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        ArgumentNullException.ThrowIfNull(completer);

        MikrotikScheduledJob job = workItem.Job;
        Stopwatch stopwatch = Stopwatch.StartNew();

        try
        {
            if (completer.IsImportAbortedOrStopping(job.ImportId) || cancellationToken.IsCancellationRequested)
            {
                CompleteCancelled(workItem, completer, stopwatch.Elapsed, job);
                return;
            }

            DateTime utcNow = timeProvider.GetUtcNow().UtcDateTime;
            if (utcNow >= job.DateStopUtc)
            {
                logger.LogWarning(
                    "Job expired while waiting for an execution worker. ImportId={ImportId}, JobId={JobId}, RowNumber={RowNumber}, RouterName={RouterName}, RouterIp={RouterIp}, DateStartUtc={DateStartUtc}, DateStopUtc={DateStopUtc}, UtcNow={UtcNow}, JobOutcome={JobOutcome}",
                    job.ImportId,
                    job.JobId,
                    job.RowNumber,
                    job.RouterName,
                    job.RouterIp,
                    job.DateStartUtc,
                    job.DateStopUtc,
                    utcNow,
                    nameof(ScheduledJobTerminalState.Expired));
                completer.CompleteDispatchedJob(
                    workItem.EntryToken,
                    ScheduledJobTerminalState.Expired,
                    stopwatch.Elapsed);
                return;
            }

            if (utcNow < job.DateStartUtc)
            {
                logger.LogWarning(
                    "Job not yet eligible at worker start; returning to scheduler. ImportId={ImportId}, JobId={JobId}, DateStartUtc={DateStartUtc}, UtcNow={UtcNow}",
                    job.ImportId,
                    job.JobId,
                    job.DateStartUtc,
                    utcNow);
                if (!completer.TryRequeueDispatchedJob(workItem.EntryToken))
                {
                    CompleteCancelled(workItem, completer, stopwatch.Elapsed, job);
                }

                return;
            }

            if (!mikroTikOptions.Value.Enabled)
            {
                logger.LogError(
                    "MikroTik integration is disabled; cannot execute job. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, JobOutcome={JobOutcome}",
                    job.ImportId,
                    job.JobId,
                    job.RouterName,
                    job.RouterIp,
                    nameof(ScheduledJobTerminalState.Failed));
                completer.CompleteDispatchedJob(
                    workItem.EntryToken,
                    ScheduledJobTerminalState.Failed,
                    stopwatch.Elapsed);
                return;
            }

            using DeviceLogScope deviceScope = DeviceLogScope.Begin(
                job,
                deviceLogWriter,
                deviceLogIdentityRegistry,
                timeProvider);

            using (DeviceLogging.BeginServiceOnly())
            {
                logger.LogInformation(
                    "Router job started. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}",
                    job.ImportId,
                    job.JobId,
                    job.RouterName,
                    job.RouterIp);
            }

            // Concise device-visible start — correlation belongs in the session header only.
            logger.LogInformation("Router job started");

            using (DeviceLogging.BeginServiceOnly())
            {
                logger.LogInformation("Credential resolution attempted");
            }

            IReadOnlyList<RouterCredentials>? credentialSets;
            try
            {
                credentialSets = await ResolveCredentialsAsync(job, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CompleteCancelled(workItem, completer, stopwatch.Elapsed, job);
                return;
            }

            if (credentialSets is null || credentialSets.Count == 0)
            {
                logger.LogError("Credential resolution failed");
                using (DeviceLogging.BeginServiceOnly())
                {
                    logger.LogError(
                        "Credential resolution failed. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, JobOutcome={JobOutcome}",
                        job.ImportId,
                        job.JobId,
                        job.RouterName,
                        job.RouterIp,
                        nameof(ScheduledJobTerminalState.Failed));
                }

                completer.CompleteDispatchedJob(
                    workItem.EntryToken,
                    ScheduledJobTerminalState.Failed,
                    stopwatch.Elapsed);
                return;
            }

            using (DeviceLogging.BeginServiceOnly())
            {
                logger.LogInformation(
                    "Credential resolution successful ({CredentialSetCount} credential sets)",
                    credentialSets.Count);
            }

            string host = job.RouterIp.ToString();

            logger.LogInformation("Connection attempt started");

            ITikConnection? connection = null;
            RouterCredentials credentials;
            try
            {
                // Connect/login only — transient retry applies exclusively to this boundary.
                // Upgrade-stage reconnects are owned by the upgrade executor and are not retried here.
                try
                {
                    (connection, credentials) = await ConnectWithCredentialFallbackAsync(
                            host,
                            credentialSets,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception connectEx)
                {
                    if (connectEx is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }

                    HandleConnectFailure(connectEx, workItem, completer, stopwatch, job);
                    return;
                }

                // Authenticated session established. Authentication failures are forgiven.
                // Connection failures from CreateAsync are forgiven, but FirmwareTransport failures
                // must keep ConnectionFailureCount so fetch retries share the same attempt budget.
                job.AuthenticationFailureCount = 0;
                if (job.LastRetryFailureCategory is not JobRetryFailureCategory.FirmwareTransport)
                {
                    job.ConnectionFailureCount = 0;
                }

                job.NextRetryUtc = null;

                logger.LogInformation("Connected successfully");

                MikrotikDeviceInfo deviceInfo;
                try
                {
                    deviceInfo = await deviceInfoReader
                        .ReadDeviceInfoAsync(connection, host, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    stopwatch.Stop();
                    logger.LogError(ex, "Device information retrieval failed");
                    using (DeviceLogging.BeginServiceOnly())
                    {
                        logger.LogError(
                            ex,
                            "Device information retrieval failed. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, JobOutcome={JobOutcome}",
                            job.ImportId,
                            job.JobId,
                            job.RouterName,
                            job.RouterIp,
                            nameof(ScheduledJobTerminalState.Failed));
                    }

                    SafeDispose(connection, workItem, completer, stopwatch, job, alreadyFailed: true);
                    return;
                }

                deviceScope.SetRouterIdentity(deviceInfo.Identity);
                logger.LogInformation("Device identity: {RouterIdentity}", deviceInfo.Identity);
                logger.LogInformation("RouterOS version: {RouterOsVersion}", deviceInfo.Version);
                logger.LogInformation("Architecture: {Architecture}", deviceInfo.ArchitectureName);
                logger.LogInformation(
                    "Board: {BoardName}, platform: {Platform}, uptime: {Uptime}",
                    deviceInfo.BoardName,
                    deviceInfo.Platform,
                    deviceInfo.Uptime);

                MikrotikPreflightResult preflight = MikrotikPreflightResult.FromDeviceInfo(
                    host,
                    deviceInfo,
                    timeProvider.GetUtcNow(),
                    stopwatch.Elapsed);

                if (preflight.Status != MikrotikPreflightStatus.Succeeded)
                {
                    logger.LogError(
                        "Pre-flight validation failed: {FailureReason}",
                        preflight.FailureReason);
                    using (DeviceLogging.BeginServiceOnly())
                    {
                        logger.LogError(
                            "Pre-flight validation failed. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, FailureReason={FailureReason}, JobOutcome={JobOutcome}",
                            job.ImportId,
                            job.JobId,
                            job.RouterName,
                            job.RouterIp,
                            preflight.FailureReason,
                            nameof(ScheduledJobTerminalState.Failed));
                    }

                    SafeDispose(connection, workItem, completer, stopwatch, job, alreadyFailed: true);
                    return;
                }

                RouterOsV7TargetSnapshot? v7Target = v7TargetProvider.TryGetCurrent();
                logger.LogInformation(
                    "Compatibility assessment started (v6Stepping={V6Stepping}, v7Target={V7Target})",
                    RouterOsUpgradeVersions.V6SteppingVersionText,
                    v7Target?.VersionText ?? "(unavailable)");

                DeviceCompatibilityAssessment assessment = compatibilityAssessor.Assess(
                    host,
                    deviceInfo,
                    timeProvider.GetUtcNow());

                deviceScope.SetAssessmentProperties(
                    assessment.RouterOsVersionRaw,
                    assessment.Architecture,
                    assessment.TargetRouterOsVersion,
                    assessment.OverallStatus.ToString());

                foreach (AssessmentFinding finding in assessment.Findings)
                {
                    LogFinding(finding);
                }

                logger.LogInformation(
                    "Assessment result: {AssessmentStatus} (packages={PackageCompatibility}, path={UpgradePath}, routerboard={RouterboardAssessment}, match={MatchingPackage})",
                    assessment.OverallStatus,
                    assessment.PackageCompatibility,
                    assessment.UpgradePath,
                    assessment.RouterboardAssessment,
                    assessment.MatchingPackageFileName);

                UpgradeExecutionResult upgradeResult = await upgradeExecutor
                    .ExecuteAsync(
                        connection,
                        job,
                        deviceInfo,
                        assessment,
                        credentials.Username,
                        credentials.Password,
                        () =>
                        {
                            DateTime now = timeProvider.GetUtcNow().UtcDateTime;
                            return now >= job.DateStartUtc && now < job.DateStopUtc
                                && !completer.IsImportAbortedOrStopping(job.ImportId)
                                && !cancellationToken.IsCancellationRequested;
                        },
                        cancellationToken)
                    .ConfigureAwait(false);

                job.OspfMigration = upgradeResult.OspfMigration;
                job.OspfFailureCodes = upgradeResult.OspfFailureCodes;

                using (DeviceLogging.BeginServiceSummary())
                {
                    logger.LogInformation(
                        "Final upgrade outcome: {UpgradeOutcome} (completedStage={CompletedStage}, version={PostUpgradeVersion}, ospfMigration={OspfMigration}, ospfFailureCodes={OspfFailureCodes}, detail={UpgradeDetail}, enabled={FirmwareUpgradeEnabled})",
                        upgradeResult.Outcome,
                        upgradeResult.CompletedStage,
                        upgradeResult.PostUpgradeVersion,
                        upgradeResult.OspfMigration,
                        string.Join(",", upgradeResult.OspfFailureCodes),
                        upgradeResult.Detail,
                        upgradeOptions.Value.Enabled);
                }

                using (DeviceLogging.BeginServiceOnly())
                {
                    logger.LogInformation(
                        "Upgrade outcome correlation. ImportId={ImportId}, JobId={JobId}, RouterIp={RouterIp}, UpgradeOutcome={UpgradeOutcome}",
                        job.ImportId,
                        job.JobId,
                        job.RouterIp,
                        upgradeResult.Outcome);
                }

                // Ownership: RouterJobExecutor always owns Conn₀ from CreateAsync until this point.
                // Upgrade stages must not dispose Conn₀ (including after reboot). Dispose whether or
                // not a reboot occurred — after reboot the peer session is dead but the handle remains ours.
                Exception? disconnectError = Disconnect(connection, job);
                connection = null;
                if (disconnectError is not null)
                {
                    if (!upgradeResult.RebootInitiated)
                    {
                        stopwatch.Stop();
                        logger.LogError(disconnectError, "Disconnection failure");
                        using (DeviceLogging.BeginServiceOnly())
                        {
                            logger.LogError(
                                disconnectError,
                                "Disconnection failure. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, AssessmentStatus={AssessmentStatus}, Duration={Duration}, JobOutcome={JobOutcome}",
                                job.ImportId,
                                job.JobId,
                                job.RouterName,
                                job.RouterIp,
                                assessment.OverallStatus,
                                stopwatch.Elapsed,
                                nameof(ScheduledJobTerminalState.Failed));
                        }

                        completer.CompleteDispatchedJob(
                            workItem.EntryToken,
                            ScheduledJobTerminalState.Failed,
                            stopwatch.Elapsed,
                            disconnectError);
                        return;
                    }

                    // After reboot, dispose failures are expected more often; do not override upgrade outcome.
                    logger.LogDebug(
                        disconnectError,
                        "Dispose of Conn₀ after RebootInitiated reported an error; upgrade outcome is unchanged");
                }
                else if (!upgradeResult.RebootInitiated)
                {
                    logger.LogInformation("Connection disconnected successfully");
                }

                stopwatch.Stop();

                // TransportRetryEligible (not merely !RebootInitiated): a prior verified stage may have
                // rebooted while the failing stage never reached install — that attempt remains requeueable.
                if (upgradeResult.Outcome == UpgradeOutcome.TransientTransportFailure
                    && upgradeResult.TransportRetryEligible)
                {
                    HandleTransientTransportFailure(
                        upgradeResult,
                        workItem,
                        completer,
                        stopwatch,
                        job,
                        assessment.OverallStatus);
                    return;
                }

                (ScheduledJobTerminalState terminal, bool success) = MapUpgradeOutcome(upgradeResult.Outcome);
                using (DeviceLogging.BeginServiceSummary())
                {
                    logger.LogInformation(
                        "Final job outcome: {JobOutcome} (assessment={AssessmentStatus}, upgrade={UpgradeOutcome}, duration={Duration})",
                        terminal,
                        assessment.OverallStatus,
                        upgradeResult.Outcome,
                        stopwatch.Elapsed);
                }
                completer.CompleteDispatchedJob(
                    workItem.EntryToken,
                    terminal,
                    stopwatch.Elapsed,
                    success ? null : TagWithUpgradeOutcome(
                        upgradeResult.Failure
                        ?? new InvalidOperationException(upgradeResult.Detail ?? upgradeResult.Outcome.ToString()),
                        upgradeResult.Outcome));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (connection is not null)
                {
                    try
                    {
                        connection.Dispose();
                    }
                    catch
                    {
                    }
                }

                CompleteCancelled(workItem, completer, stopwatch.Elapsed, job);
            }
            catch (Exception ex)
            {
                if (connection is not null)
                {
                    try
                    {
                        connection.Dispose();
                    }
                    catch
                    {
                    }
                }

                // Post-connect failures (device info, upgrade, disconnect) are not transient
                // connect/login retries — preserve existing terminal failure behaviour.
                stopwatch.Stop();
                logger.LogError(ex, "Router job execution failed after connect");
                using (DeviceLogging.BeginServiceOnly())
                {
                    logger.LogError(
                        ex,
                        "Router job execution failed after connect. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, JobOutcome={JobOutcome}",
                        job.ImportId,
                        job.JobId,
                        job.RouterName,
                        job.RouterIp,
                        nameof(ScheduledJobTerminalState.Failed));
                }

                completer.CompleteDispatchedJob(
                    workItem.EntryToken,
                    ScheduledJobTerminalState.Failed,
                    stopwatch.Elapsed,
                    ex);
            }
        }
        catch (Exception ex)
        {
            // Outer catch may run with or without an ambient DeviceLogScope.
            logger.LogError(ex, "Unexpected execution exception");
            using (DeviceLogging.BeginServiceOnly())
            {
                logger.LogError(
                    ex,
                    "Unexpected execution exception. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, JobOutcome={JobOutcome}",
                    job.ImportId,
                    job.JobId,
                    job.RouterName,
                    job.RouterIp,
                    nameof(ScheduledJobTerminalState.Failed));
            }

            completer.CompleteDispatchedJob(
                workItem.EntryToken,
                ScheduledJobTerminalState.Failed,
                stopwatch.Elapsed,
                ex);
        }
    }

    /// <summary>
    /// Requeues a job after a transient package-fetch / transport failure using the Connection
    /// retry delay and unsuccessful-attempt budget. Installation/reboot must not have started.
    /// </summary>
    private void HandleTransientTransportFailure(
        UpgradeExecutionResult upgradeResult,
        RouterJobWorkItem workItem,
        IRouterJobExecutionCompleter completer,
        Stopwatch stopwatch,
        MikrotikScheduledJob job,
        DeviceAssessmentStatus assessmentStatus)
    {
        Exception error = upgradeResult.Failure
            ?? new IOException(upgradeResult.Detail ?? "Transient firmware transport failure.");
        string reason = $"{error.GetType().Name}: {upgradeResult.Detail ?? error.Message}";

        logger.LogWarning(
            error,
            "Transient firmware transport failure during package fetch. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, ConnectionFailures={ConnectionFailures}, Detail={Detail}",
            job.ImportId,
            job.JobId,
            job.RouterName,
            job.RouterIp,
            job.ConnectionFailureCount,
            upgradeResult.Detail);

        if (completer.TryScheduleTransientRetry(
                workItem.EntryToken,
                JobRetryFailureCategory.FirmwareTransport,
                reason,
                error))
        {
            using (DeviceLogging.BeginServiceSummary())
            {
                logger.LogInformation(
                    "Job delayed for retry after {FailureCategory} failure (nextRetryUtc={NextRetryUtc}, connectionFailures={ConnectionFailures}, authenticationFailures={AuthenticationFailures})",
                    JobRetryFailureCategory.FirmwareTransport,
                    job.NextRetryUtc,
                    job.ConnectionFailureCount,
                    job.AuthenticationFailureCount);
            }

            return;
        }

        using (DeviceLogging.BeginServiceOnly())
        {
            logger.LogError(
                error,
                "Router {FailureCategory} failure is terminal. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, ConnectionFailures={ConnectionFailures}, AuthenticationFailures={AuthenticationFailures}, AssessmentStatus={AssessmentStatus}, JobOutcome={JobOutcome}",
                JobRetryFailureCategory.FirmwareTransport,
                job.ImportId,
                job.JobId,
                job.RouterName,
                job.RouterIp,
                job.ConnectionFailureCount,
                job.AuthenticationFailureCount,
                assessmentStatus,
                nameof(ScheduledJobTerminalState.Failed));
        }

        using (DeviceLogging.BeginServiceSummary())
        {
            logger.LogInformation(
                "Final job outcome: {JobOutcome} (exhausted {FailureCategory} retries, assessment={AssessmentStatus}, upgrade={UpgradeOutcome}, duration={Duration})",
                nameof(ScheduledJobTerminalState.Failed),
                JobRetryFailureCategory.FirmwareTransport,
                assessmentStatus,
                upgradeResult.Outcome,
                stopwatch.Elapsed);
        }

        completer.CompleteDispatchedJob(
            workItem.EntryToken,
            ScheduledJobTerminalState.Failed,
            stopwatch.Elapsed,
            TagWithUpgradeOutcome(error, upgradeResult.Outcome));
    }

    /// <summary><see cref="Exception.Data"/> key carrying the <see cref="UpgradeOutcome"/> for terminal logging.</summary>
    internal const string UpgradeOutcomeDataKey = "MikrotikWorker.UpgradeOutcome";

    /// <summary>Records <paramref name="outcome"/> on <paramref name="error"/> so terminal logging can report it.</summary>
    private static Exception TagWithUpgradeOutcome(Exception error, UpgradeOutcome outcome)
    {
        error.Data[UpgradeOutcomeDataKey] = outcome;
        return error;
    }

    /// <summary>
    /// Classifies a CreateAsync failure. Retryable outcomes requeue without holding a worker slot;
    /// cancellation does not consume a retry attempt; other failures are terminal.
    /// </summary>
    private void HandleConnectFailure(
        Exception connectEx,
        RouterJobWorkItem workItem,
        IRouterJobExecutionCompleter completer,
        Stopwatch stopwatch,
        MikrotikScheduledJob job)
    {
        stopwatch.Stop();
        MikrotikConnectFailureClassifier.Kind kind = MikrotikConnectFailureClassifier.Classify(connectEx);

        if (kind == MikrotikConnectFailureClassifier.Kind.Cancellation)
        {
            CompleteCancelled(workItem, completer, stopwatch.Elapsed, job);
            return;
        }

        if (kind is MikrotikConnectFailureClassifier.Kind.RetryableConnection
            or MikrotikConnectFailureClassifier.Kind.RetryableAuthentication)
        {
            JobRetryFailureCategory category = kind == MikrotikConnectFailureClassifier.Kind.RetryableAuthentication
                ? JobRetryFailureCategory.Authentication
                : JobRetryFailureCategory.Connection;

            // Never include credentials; prefer exception type + safe message.
            string reason = $"{connectEx.GetType().Name}: {connectEx.Message}";

            logger.LogWarning(
                connectEx,
                "Router {FailureCategory} failure during connect/login. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, ConnectionFailures={ConnectionFailures}, AuthenticationFailures={AuthenticationFailures}",
                category,
                job.ImportId,
                job.JobId,
                job.RouterName,
                job.RouterIp,
                job.ConnectionFailureCount,
                job.AuthenticationFailureCount);

            if (completer.TryScheduleTransientRetry(workItem.EntryToken, category, reason, connectEx))
            {
                using (DeviceLogging.BeginServiceSummary())
                {
                    logger.LogInformation(
                        "Job delayed for retry after {FailureCategory} failure (nextRetryUtc={NextRetryUtc}, connectionFailures={ConnectionFailures}, authenticationFailures={AuthenticationFailures})",
                        category,
                        job.NextRetryUtc,
                        job.ConnectionFailureCount,
                        job.AuthenticationFailureCount);
                }

                return;
            }

            using (DeviceLogging.BeginServiceOnly())
            {
                logger.LogError(
                    connectEx,
                    "Router {FailureCategory} failure is terminal. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, ConnectionFailures={ConnectionFailures}, AuthenticationFailures={AuthenticationFailures}, JobOutcome={JobOutcome}",
                    category,
                    job.ImportId,
                    job.JobId,
                    job.RouterName,
                    job.RouterIp,
                    job.ConnectionFailureCount,
                    job.AuthenticationFailureCount,
                    nameof(ScheduledJobTerminalState.Failed));
            }

            using (DeviceLogging.BeginServiceSummary())
            {
                logger.LogInformation(
                    "Final job outcome: {JobOutcome} (exhausted {FailureCategory} retries)",
                    nameof(ScheduledJobTerminalState.Failed),
                    category);
            }

            completer.CompleteDispatchedJob(
                workItem.EntryToken,
                ScheduledJobTerminalState.Failed,
                stopwatch.Elapsed,
                connectEx);
            return;
        }

        logger.LogError(connectEx, "Router connect/login failed permanently");
        using (DeviceLogging.BeginServiceOnly())
        {
            logger.LogError(
                connectEx,
                "Router connect/login failed permanently. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, JobOutcome={JobOutcome}",
                job.ImportId,
                job.JobId,
                job.RouterName,
                job.RouterIp,
                nameof(ScheduledJobTerminalState.Failed));
        }

        completer.CompleteDispatchedJob(
            workItem.EntryToken,
            ScheduledJobTerminalState.Failed,
            stopwatch.Elapsed,
            connectEx);
    }

    /// <summary>Logs one assessment finding at Error/Warning/Information based on severity.</summary>
    private void LogFinding(AssessmentFinding finding)
    {
        const string template =
            "Compatibility check: {FindingSeverity} {FindingCode} — {FindingMessage}";

        switch (finding.Severity)
        {
            case AssessmentFindingSeverity.Blocker:
                logger.LogError(template, finding.Severity, finding.Code, finding.Message);
                break;
            case AssessmentFindingSeverity.Warning:
                logger.LogWarning(template, finding.Severity, finding.Code, finding.Message);
                break;
            default:
                logger.LogInformation(template, finding.Severity, finding.Code, finding.Message);
                break;
        }
    }

    /// <summary>
    /// Disposes Conn₀ after a pre-upgrade failure path. Disconnect errors become Failed;
    /// otherwise completes Failed when <paramref name="alreadyFailed"/> is true.
    /// </summary>
    private void SafeDispose(
        ITikConnection connection,
        RouterJobWorkItem workItem,
        IRouterJobExecutionCompleter completer,
        Stopwatch stopwatch,
        MikrotikScheduledJob job,
        bool alreadyFailed)
    {
        Exception? disconnectError = Disconnect(connection, job);
        if (disconnectError is not null)
        {
            logger.LogError(disconnectError, "Disconnection failure");
            using (DeviceLogging.BeginServiceOnly())
            {
                logger.LogError(
                    disconnectError,
                    "Disconnection failure. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, JobOutcome={JobOutcome}",
                    job.ImportId,
                    job.JobId,
                    job.RouterName,
                    job.RouterIp,
                    nameof(ScheduledJobTerminalState.Failed));
            }

            completer.CompleteDispatchedJob(
                workItem.EntryToken,
                ScheduledJobTerminalState.Failed,
                stopwatch.Elapsed,
                disconnectError);
            return;
        }

        logger.LogInformation("Connection disconnected successfully");

        if (alreadyFailed)
        {
            using (DeviceLogging.BeginServiceSummary())
            {
                logger.LogInformation(
                    "Final job outcome: {JobOutcome}",
                    nameof(ScheduledJobTerminalState.Failed));
            }

            completer.CompleteDispatchedJob(
                workItem.EntryToken,
                ScheduledJobTerminalState.Failed,
                stopwatch.Elapsed);
        }
    }

    /// <summary>Disposes the connection; returns any exception without throwing.</summary>
    private Exception? Disconnect(ITikConnection connection, MikrotikScheduledJob _)
    {
        try
        {
            logger.LogInformation("Connection disconnect started");
            connection.Dispose();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// Opens Conn₀ trying each credential set in order. An authentication refusal moves on to the
    /// next set; any other failure is rethrown immediately. When every set is refused, the last
    /// authentication exception is rethrown so the caller schedules the authentication retry.
    /// </summary>
    /// <returns>The authenticated connection and the credential set that succeeded.</returns>
    private async Task<(ITikConnection Connection, RouterCredentials Credentials)> ConnectWithCredentialFallbackAsync(
        string host,
        IReadOnlyList<RouterCredentials> credentialSets,
        CancellationToken cancellationToken)
    {
        for (int index = 0; ; index++)
        {
            RouterCredentials candidate = credentialSets[index];
            int setNumber = index + 1;
            try
            {
                ITikConnection connection = await connectionFactory
                    .CreateAsync(
                        new MikrotikConnectionOptions
                        {
                            Host = host,
                            Username = candidate.Username,
                            Password = candidate.Password,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);

                if (credentialSets.Count > 1)
                {
                    logger.LogInformation(
                        "Authenticated using credential set {CredentialSet} of {CredentialSetCount}",
                        setNumber,
                        credentialSets.Count);
                }

                return (connection, candidate);
            }
            catch (Exception ex) when (
                MikrotikConnectFailureClassifier.Classify(ex) == MikrotikConnectFailureClassifier.Kind.RetryableAuthentication)
            {
                if (setNumber < credentialSets.Count)
                {
                    logger.LogWarning(
                        "Authentication failed using credential set {CredentialSet} of {CredentialSetCount}; trying next credential set",
                        setNumber,
                        credentialSets.Count);
                    continue;
                }

                logger.LogError(
                    "Authentication failed using all {CredentialSetCount} credential sets",
                    credentialSets.Count);
                throw;
            }
        }
    }

    /// <summary>
    /// Resolves credential sets for the job; returns null on non-cancel failure (caller marks Failed).
    /// </summary>
    private async Task<IReadOnlyList<RouterCredentials>?> ResolveCredentialsAsync(
        MikrotikScheduledJob job,
        CancellationToken cancellationToken)
    {
        try
        {
            return await credentialResolver.ResolveAsync(job, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Credential resolution failed");
            using (DeviceLogging.BeginServiceOnly())
            {
                logger.LogError(
                    ex,
                    "Credential resolution failed. ImportId={ImportId}, JobId={JobId}, RouterName={RouterName}, RouterIp={RouterIp}, JobOutcome={JobOutcome}",
                    job.ImportId,
                    job.JobId,
                    job.RouterName,
                    job.RouterIp,
                    nameof(ScheduledJobTerminalState.Failed));
            }

            return null;
        }
    }

    /// <summary>Logs and completes the dispatched job as <see cref="ScheduledJobTerminalState.Cancelled"/>.</summary>
    private void CompleteCancelled(
        RouterJobWorkItem workItem,
        IRouterJobExecutionCompleter completer,
        TimeSpan elapsed,
        MikrotikScheduledJob job)
    {
        logger.LogWarning("Job cancelled");
        using (DeviceLogging.BeginServiceOnly())
        {
            logger.LogWarning(
                "Job cancelled. ImportId={ImportId}, JobId={JobId}, RowNumber={RowNumber}, RouterName={RouterName}, RouterIp={RouterIp}, JobOutcome={JobOutcome}",
                job.ImportId,
                job.JobId,
                job.RowNumber,
                job.RouterName,
                job.RouterIp,
                nameof(ScheduledJobTerminalState.Cancelled));
        }

        completer.CompleteDispatchedJob(
            workItem.EntryToken,
            ScheduledJobTerminalState.Cancelled,
            elapsed);
    }

    /// <summary>
    /// Maps an upgrade outcome to a truthful terminal job state. Only a verified RouterOS 7 target
    /// (<see cref="ScheduledJobTerminalState.Succeeded"/>) or an already-verified target
    /// (<see cref="ScheduledJobTerminalState.AlreadyUpToDate"/>) count as success.
    /// </summary>
    internal static (ScheduledJobTerminalState Terminal, bool Success) MapUpgradeOutcome(UpgradeOutcome outcome) =>
        outcome switch
        {
            // True success: verified on (or completed workflow for) the configured ROS7 target.
            UpgradeOutcome.UpgradeSucceeded => (ScheduledJobTerminalState.Succeeded, true),

            // Already on target — success-like, distinct from an upgrade that ran.
            UpgradeOutcome.SkippedAlreadyAtTarget => (ScheduledJobTerminalState.AlreadyUpToDate, true),

            // Admin kill-switch: never report success when the upgrade did not run.
            UpgradeOutcome.SkippedUpgradeDisabled => (ScheduledJobTerminalState.Failed, false),

            // Prerequisites / policy / no-downgrade.
            UpgradeOutcome.PolicyBlocked => (ScheduledJobTerminalState.Blocked, false),
            UpgradeOutcome.SkippedNewerThanTarget => (ScheduledJobTerminalState.Blocked, false),
            UpgradeOutcome.TargetUnavailable => (ScheduledJobTerminalState.Blocked, false),

            // No upgrade was attempted: must never look like success.
            UpgradeOutcome.NotAttempted => (ScheduledJobTerminalState.Failed, false),

            UpgradeOutcome.UpgradeInterrupted => (ScheduledJobTerminalState.Cancelled, false),
            // Handled before MapUpgradeOutcome when RebootInitiated is false; if mapped, treat as Failed.
            UpgradeOutcome.TransientTransportFailure => (ScheduledJobTerminalState.Failed, false),
            _ => (ScheduledJobTerminalState.Failed, false),
        };
}

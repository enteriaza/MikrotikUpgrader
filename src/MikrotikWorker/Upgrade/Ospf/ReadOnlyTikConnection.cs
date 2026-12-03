// -----------------------------------------------------------------------------
// File: ReadOnlyTikConnection.cs
//
// Description:
// Connection decorator used by the read-only OSPF pre-flight. Every command
// created through it is checked at execution time: only "/print" commands are
// allowed, and streaming/file-writing print parameters are refused. Any other
// command throws ReadOnlyCommandRefusedException before reaching the router.
//
// -----------------------------------------------------------------------------

using System.Text;
using tik4net;

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>
/// Raised when a non-read-only command is attempted through <see cref="ReadOnlyTikConnection"/>.
/// </summary>
internal sealed class ReadOnlyCommandRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// Wraps an open <see cref="ITikConnection"/> and refuses every command that is not a plain <c>/print</c>.
/// Records each allowed command so reports can show exactly what was read.
/// </summary>
internal sealed class ReadOnlyTikConnection(ITikConnection inner) : ITikConnection, ITikConnectionCapabilities
{
    /// <summary>
    /// Print parameters that stream indefinitely or write files on the router.
    /// </summary>
    private static readonly HashSet<string> ForbiddenParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "file", "follow", "follow-only", "interval",
    };

    private readonly Lock commandsLock = new();
    private readonly List<string> commandsIssued = [];

    /// <summary>
    /// Commands allowed and sent to the router, in order.
    /// </summary>
    public IReadOnlyList<string> CommandsIssued
    {
        get
        {
            lock (commandsLock)
            {
                return commandsIssued.ToList();
            }
        }
    }

    /// <inheritdoc />
    public TikConnectionCapability Capabilities =>
        inner is ITikConnectionCapabilities capabilities ? capabilities.Capabilities : TikConnectionCapability.None;

    /// <inheritdoc />
    public bool DebugEnabled { get => inner.DebugEnabled; set => inner.DebugEnabled = value; }

    /// <inheritdoc />
    public bool IsOpened => inner.IsOpened;

    /// <inheritdoc />
    public Encoding Encoding { get => inner.Encoding; set => inner.Encoding = value; }

    /// <inheritdoc />
    public int SendTimeout { get => inner.SendTimeout; set => inner.SendTimeout = value; }

    /// <inheritdoc />
    public int ReceiveTimeout { get => inner.ReceiveTimeout; set => inner.ReceiveTimeout = value; }

    /// <inheritdoc />
    public int ConnectTimeout { get => inner.ConnectTimeout; set => inner.ConnectTimeout = value; }

    /// <inheritdoc />
    public event EventHandler<TikConnectionCommCallbackEventArgs>? OnReadRow
    {
        add => inner.OnReadRow += value;
        remove => inner.OnReadRow -= value;
    }

    /// <inheritdoc />
    public event EventHandler<TikConnectionCommCallbackEventArgs>? OnWriteRow
    {
        add => inner.OnWriteRow += value;
        remove => inner.OnWriteRow -= value;
    }

    /// <inheritdoc />
    public void Open(string host, string user, string password) => inner.Open(host, user, password);

    /// <inheritdoc />
    public void Open(string host, int port, string user, string password) => inner.Open(host, port, user, password);

    /// <inheritdoc />
    public Task OpenAsync(string host, string user, string password, CancellationToken cancellationToken = default) =>
        inner.OpenAsync(host, user, password, cancellationToken);

    /// <inheritdoc />
    public Task OpenAsync(string host, int port, string user, string password, CancellationToken cancellationToken = default) =>
        inner.OpenAsync(host, port, user, password, cancellationToken);

    /// <inheritdoc />
    public void Close() => inner.Close();

    /// <inheritdoc />
    public ITikCommand CreateCommand() => Wrap(inner.CreateCommand());

    /// <inheritdoc />
    public ITikCommand CreateCommand(TikCommandParameterFormat defaultParameterFormat) =>
        Wrap(inner.CreateCommand(defaultParameterFormat));

    /// <inheritdoc />
    public ITikCommand CreateCommand(string commandText, params ITikCommandParameter[] parameters) =>
        Wrap(inner.CreateCommand(commandText, parameters));

    /// <inheritdoc />
    public ITikCommand CreateCommand(
        string commandText,
        TikCommandParameterFormat defaultParameterFormat,
        params ITikCommandParameter[] parameters) =>
        Wrap(inner.CreateCommand(commandText, defaultParameterFormat, parameters));

    /// <inheritdoc />
    public ITikCommand CreateCommandAndParameters(string commandText, params string[] parameterNamesAndValues) =>
        Wrap(inner.CreateCommandAndParameters(commandText, parameterNamesAndValues));

    /// <inheritdoc />
    public ITikCommand CreateCommandAndParameters(
        string commandText,
        TikCommandParameterFormat defaultParameterFormat,
        params string[] parameterNamesAndValues) =>
        Wrap(inner.CreateCommandAndParameters(commandText, defaultParameterFormat, parameterNamesAndValues));

    /// <inheritdoc />
    public ITikCommandParameter CreateParameter(string name, string? value) => inner.CreateParameter(name, value);

    /// <inheritdoc />
    public ITikCommandParameter CreateParameter(string name, string? value, TikCommandParameterFormat parameterFormat) =>
        inner.CreateParameter(name, value, parameterFormat);

    /// <inheritdoc />
    public void Dispose() => inner.Dispose();

    /// <summary>
    /// Throws unless the command is a plain print, then records it.
    /// </summary>
    /// <param name="command">Inner command about to be executed.</param>
    internal void EnsureReadOnly(ITikCommand command)
    {
        string text = (command.CommandText ?? string.Empty).Trim();
        if (!text.StartsWith('/') || !text.EndsWith("/print", StringComparison.OrdinalIgnoreCase))
        {
            throw new ReadOnlyCommandRefusedException(
                $"Read-only OSPF pre-flight refused non-print command '{text}'.");
        }

        foreach (ITikCommandParameter parameter in command.Parameters)
        {
            string name = (parameter.Name ?? string.Empty).TrimStart('=', '?', '.');
            if (ForbiddenParameters.Contains(name))
            {
                throw new ReadOnlyCommandRefusedException(
                    $"Read-only OSPF pre-flight refused '{text}' with parameter '{name}'.");
            }
        }

        lock (commandsLock)
        {
            commandsIssued.Add(text);
        }
    }

    /// <summary>
    /// Wraps an inner command so its execution is guarded.
    /// </summary>
    /// <param name="command">Command created by the inner connection.</param>
    /// <returns>The guarded command.</returns>
    private ReadOnlyTikCommand Wrap(ITikCommand command) => new(command, this);
}

/// <summary>
/// Command decorator that calls <see cref="ReadOnlyTikConnection.EnsureReadOnly"/> before every execution.
/// </summary>
internal sealed class ReadOnlyTikCommand(ITikCommand inner, ReadOnlyTikConnection owner) : ITikCommand, ITikCommandAsync
{
    /// <inheritdoc />
    public ITikConnection Connection
    {
        get => owner;
        set => throw new ReadOnlyCommandRefusedException("Read-only OSPF pre-flight commands cannot be re-bound.");
    }

    /// <inheritdoc />
    public string CommandText { get => inner.CommandText; set => inner.CommandText = value; }

    /// <inheritdoc />
    public bool IsRunning => inner.IsRunning;

    /// <inheritdoc />
    public IList<ITikCommandParameter> Parameters => inner.Parameters;

    /// <inheritdoc />
    public TikCommandParameterFormat DefaultParameterFormat
    {
        get => inner.DefaultParameterFormat;
        set => inner.DefaultParameterFormat = value;
    }

    /// <inheritdoc />
    public ITikCommandParameter AddParameter(string name, string? value) => inner.AddParameter(name, value);

    /// <inheritdoc />
    public ITikCommandParameter AddParameter(string name, string? value, TikCommandParameterFormat parameterFormat) =>
        inner.AddParameter(name, value, parameterFormat);

    /// <inheritdoc />
    public ITikCommand WithParameter(string name, string value)
    {
        inner.WithParameter(name, value);
        return this;
    }

    /// <inheritdoc />
    public ITikCommand WithParameter(string name, string value, TikCommandParameterFormat parameterFormat)
    {
        inner.WithParameter(name, value, parameterFormat);
        return this;
    }

    /// <inheritdoc />
    public IEnumerable<ITikCommandParameter> AddParameterAndValues(params string[] parameterNamesAndValues) =>
        inner.AddParameterAndValues(parameterNamesAndValues);

    /// <inheritdoc />
    public void ExecuteNonQuery()
    {
        owner.EnsureReadOnly(inner);
        inner.ExecuteNonQuery();
    }

    /// <inheritdoc />
    public string ExecuteScalar()
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteScalar();
    }

    /// <inheritdoc />
    public string ExecuteScalar(string target)
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteScalar(target);
    }

    /// <inheritdoc />
    public string? ExecuteScalarOrDefault()
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteScalarOrDefault();
    }

    /// <inheritdoc />
    public string? ExecuteScalarOrDefault(string? defaultValue)
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteScalarOrDefault(defaultValue);
    }

    /// <inheritdoc />
    public string? ExecuteScalarOrDefault(string? defaultValue, string target)
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteScalarOrDefault(defaultValue, target);
    }

    /// <inheritdoc />
    public ITikReSentence ExecuteSingleRow()
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteSingleRow();
    }

    /// <inheritdoc />
    public ITikReSentence? ExecuteSingleRowOrDefault()
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteSingleRowOrDefault();
    }

    /// <inheritdoc />
    public IEnumerable<ITikReSentence> ExecuteList()
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteList();
    }

    /// <inheritdoc />
    public IEnumerable<ITikReSentence> ExecuteList(params string[] proplistFields)
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteList(proplistFields);
    }

    /// <inheritdoc />
    public IEnumerable<ITikReSentence> ExecuteListWithDuration(int durationSec)
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteListWithDuration(durationSec);
    }

    /// <inheritdoc />
    public IEnumerable<ITikReSentence> ExecuteListWithDuration(
        int durationSec,
        out bool wasAborted,
        out string? abortReason)
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteListWithDuration(durationSec, out wasAborted, out abortReason);
    }

    /// <inheritdoc />
    public IEnumerable<ITikReSentence> ExecuteListUntilDone(int? timeoutMs = null)
    {
        owner.EnsureReadOnly(inner);
        return inner.ExecuteListUntilDone(timeoutMs);
    }

    /// <inheritdoc />
    public void ExecuteWithCallback(
        Action<ITikReSentence> oneResponseCallback,
        Action<ITikTrapSentence>? trapCallback,
        Action? doneCallback)
    {
        owner.EnsureReadOnly(inner);
        inner.ExecuteWithCallback(oneResponseCallback, trapCallback, doneCallback);
    }

    /// <inheritdoc />
    public void Cancel() => inner.Cancel();

    /// <inheritdoc />
    public void CancelAndJoin() => inner.CancelAndJoin();

    /// <inheritdoc />
    public bool CancelAndJoin(int milisecondsTimeout) => inner.CancelAndJoin(milisecondsTimeout);

    /// <inheritdoc />
    public Task ExecuteNonQueryAsync(CancellationToken cancellationToken = default)
    {
        owner.EnsureReadOnly(inner);
        return TikCommandAsyncExtensions.ExecuteNonQueryAsync(inner, cancellationToken);
    }

    /// <inheritdoc />
    public Task<string> ExecuteScalarAsync(CancellationToken cancellationToken = default)
    {
        owner.EnsureReadOnly(inner);
        return TikCommandAsyncExtensions.ExecuteScalarAsync(inner, cancellationToken);
    }

    /// <inheritdoc />
    public Task<string> ExecuteScalarAsync(string target, CancellationToken cancellationToken = default)
    {
        owner.EnsureReadOnly(inner);
        return TikCommandAsyncExtensions.ExecuteScalarAsync(inner, target, cancellationToken);
    }

    /// <inheritdoc />
    public Task<string?> ExecuteScalarOrDefaultAsync(
        string? defaultValue = null,
        string? target = null,
        CancellationToken cancellationToken = default)
    {
        owner.EnsureReadOnly(inner);
        return TikCommandAsyncExtensions.ExecuteScalarOrDefaultAsync(inner, defaultValue, target, cancellationToken);
    }

    /// <inheritdoc />
    public Task<ITikReSentence> ExecuteSingleRowAsync(CancellationToken cancellationToken = default)
    {
        owner.EnsureReadOnly(inner);
        return TikCommandAsyncExtensions.ExecuteSingleRowAsync(inner, cancellationToken);
    }

    /// <inheritdoc />
    public Task<ITikReSentence?> ExecuteSingleRowOrDefaultAsync(CancellationToken cancellationToken = default)
    {
        owner.EnsureReadOnly(inner);
        return TikCommandAsyncExtensions.ExecuteSingleRowOrDefaultAsync(inner, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IList<ITikReSentence>> ExecuteListAsync(CancellationToken cancellationToken = default)
    {
        owner.EnsureReadOnly(inner);
        return TikCommandAsyncExtensions.ExecuteListAsync(inner, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IList<ITikReSentence>> ExecuteListAsync(
        string[] proplistFields,
        CancellationToken cancellationToken = default)
    {
        owner.EnsureReadOnly(inner);
        return TikCommandAsyncExtensions.ExecuteListAsync(inner, proplistFields, cancellationToken);
    }
}

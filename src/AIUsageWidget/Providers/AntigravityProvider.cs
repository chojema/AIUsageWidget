using System.Diagnostics;
using System.Text;
using AIUsageWidget.Core;

namespace AIUsageWidget.Providers;

/// <summary>
/// Reads Antigravity limits with the CLI's read-only print-mode command
/// <c>agy -p /usage --output-format json</c>. The arguments go straight to the executable,
/// never through a shell: a shell such as Git Bash may rewrite "/usage" into a file path,
/// which the CLI would then treat as a prompt.
/// </summary>
public sealed class AntigravityProvider : IUsageProvider
{
    private static readonly TimeSpan SignedOutRetry = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MissingCliRetry = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(24);

    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _refresh = new(0);
    private readonly IntervalSetting _interval = new(TimeSpan.FromMinutes(5));
    private readonly object _gate = new();
    private readonly Func<CancellationToken, Task<(string Stdout, string Stderr, int ExitCode)?>>? _queryRunner;
    private IReadOnlyList<AntigravityGroup> _groups = [];
    private DateTimeOffset? _updatedAt;
    private string? _selectedGroup;
    private volatile bool _halted;
    private DateTimeOffset? _lastUpdate;

    public AntigravityProvider(string? selectedGroup) : this(selectedGroup, null)
    {
    }

    internal AntigravityProvider(
        string? selectedGroup,
        Func<CancellationToken, Task<(string Stdout, string Stderr, int ExitCode)?>>? queryRunner)
    {
        _selectedGroup = selectedGroup;
        _queryRunner = queryRunner;
    }

    public ProviderId Id => ProviderId.Antigravity;

    public ProviderSnapshot Current { get; private set; } = ProviderSnapshot.Of(ProviderId.Antigravity, ProviderState.Starting);

    public ProviderSnapshot Argon { get; private set; } = new(ProviderId.Antigravity,
        ProviderState.Starting, Label: AntigravityUsageParser.ArgonGroup);

    public event Action<ProviderSnapshot>? Changed;

    /// <summary>Group names from the last successful read, in the CLI's order.</summary>
    public IReadOnlyList<string> GroupNames
    {
        get
        {
            lock (_gate)
            {
                return _groups.Where(g => g.Name != AntigravityUsageParser.ArgonGroup).Select(g => g.Name).ToList();
            }
        }
    }

    /// <summary>The group currently shown, after falling back when the selection is unavailable.</summary>
    public string? ShownGroup
    {
        get
        {
            lock (_gate)
            {
                return AntigravityUsageParser.Select(_groups, _selectedGroup)?.Name;
            }
        }
    }

    private bool _started;

    public void Start()
    {
        _started = true;
        _ = Task.Run(RunAsync);
    }

    public void SetInterval(TimeSpan? interval)
    {
        _interval.Set(interval);
        if (_started && !_halted)
        {
            SignalRefresh(); // Re-evaluate the current wait with the new interval.
        }
    }

    public void Refresh()
    {
        _halted = false;
        SignalRefresh();
    }

    private void SignalRefresh()
    {
        if (_refresh.CurrentCount == 0)
        {
            _refresh.Release();
        }
    }

    public void SelectGroup(string? name)
    {
        lock (_gate)
        {
            _selectedGroup = name;
        }
        if (_groups.Count > 0)
        {
            PublishGroups();
        }
    }

    private async Task RunAsync()
    {
        CancellationToken token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            TimeSpan next = _interval.Delay;
            try
            {
                (string stdout, string stderr, int exitCode)? result = await QueryOnceAsync(token);
                if (result is not { } output)
                {
                    Publish(ProviderSnapshot.Of(Id, ProviderState.NotInstalled));
                    await Wait(MissingCliRetry, token);
                    continue;
                }
                next = Handle(output.stdout, output.stderr, output.exitCode);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException
                                           or System.ComponentModel.Win32Exception)
            {
                Publish(ProviderSnapshot.Of(Id, ProviderState.Error, ex.GetType().Name));
            }

            if (_halted)
            {
                while (_halted && !token.IsCancellationRequested)
                {
                    await Wait(Timeout.InfiniteTimeSpan, token);
                }
                continue;
            }

            if (_queryRunner is null)
            {
                await UpdateCliIfDueAsync(token);
            }
            await Wait(next, token);
        }
    }

    private async Task<(string Stdout, string Stderr, int ExitCode)?> QueryOnceAsync(CancellationToken token)
    {
        if (_queryRunner is not null)
        {
            return await _queryRunner(token);
        }

        ProcessStartInfo? start = CommandLocator.Build("agy", "-p", "/usage", "--output-format", "json");
        if (start is null)
        {
            return null;
        }
        DisableAutoUpdate(start);
        return await RunAsync(start, RunTimeout, token);
    }

    /// <summary>
    /// Replaces the disabled background updater. Runs between usage queries so the two never overlap,
    /// and inside the hidden console of <see cref="CommandLocator"/> so no window opens.
    /// A failed update only waits for the next attempt; it never affects the usage display.
    /// </summary>
    private async Task UpdateCliIfDueAsync(CancellationToken token)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!UpdateDue(_lastUpdate, now, UpdateInterval) ||
            CommandLocator.Build("agy", "update") is not { } start)
        {
            return;
        }
        _lastUpdate = now;
        DisableAutoUpdate(start);
        try
        {
            await RunAsync(start, UpdateTimeout, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException
                                       or System.ComponentModel.Win32Exception)
        {
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    internal static bool UpdateDue(DateTimeOffset? last, DateTimeOffset now, TimeSpan interval) =>
        last is not { } previous || now - previous >= interval;

    /// <summary>
    /// Stops the CLI's background updater for this query only. On Windows the updater starts
    /// <c>agy --version</c> with a visible console, which opens a terminal window that takes the keyboard focus.
    /// </summary>
    internal static void DisableAutoUpdate(ProcessStartInfo start) =>
        start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";

    internal TimeSpan Handle(string stdout, string stderr, int exitCode)
    {
        var (status, groups) = AntigravityUsageParser.Parse(stdout);
        switch (status)
        {
            case AntigravityParseStatus.Ok:
                lock (_gate)
                {
                    _groups = groups;
                    _updatedAt = DateTimeOffset.Now;
                }
                PublishGroups();
                return _interval.Delay;

            case AntigravityParseStatus.Unsafe:
                // The CLI did not answer as the read-only command. Stop for this session so that a
                // changed CLI can never keep spending quota in the background.
                _halted = true;
                Publish(ProviderSnapshot.Of(Id, ProviderState.Error, "unexpected-output"));
                return _interval.Delay;

            default:
                bool signedOut = (stderr + stdout).Contains("not logged in", StringComparison.OrdinalIgnoreCase)
                                 || (stderr + stdout).Contains("not authenticated", StringComparison.OrdinalIgnoreCase);
                Publish(ProviderSnapshot.Of(Id, signedOut ? ProviderState.NotSignedIn : ProviderState.Error,
                    exitCode != 0 ? $"exit {exitCode}" : status.ToString()));
                return signedOut && !_interval.IsManual ? SignedOutRetry : _interval.Delay;
        }
    }

    private void PublishGroups()
    {
        ProviderSnapshot main;
        ProviderSnapshot argon;
        lock (_gate)
        {
            main = SnapshotFor(AntigravityUsageParser.Select(_groups, _selectedGroup));
            argon = SnapshotFor(_groups.FirstOrDefault(g => g.Name == AntigravityUsageParser.ArgonGroup),
                AntigravityUsageParser.ArgonGroup);
        }
        Publish(main, argon);
    }

    private ProviderSnapshot SnapshotFor(AntigravityGroup? group, string? label = null) =>
        new(Id, group?.FiveHour is null && group?.Weekly is null ? ProviderState.WaitingForData : ProviderState.Ok,
            group?.FiveHour, group?.Weekly, _updatedAt, Label: group?.Name ?? label);

    private static async Task<(string Stdout, string Stderr, int ExitCode)> RunAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken token)
    {
        start.RedirectStandardInput = true; // No terminal, so the CLI never starts an interactive sign-in.
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.StandardOutputEncoding = Encoding.UTF8;
        start.StandardErrorEncoding = Encoding.UTF8;

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("agy did not start");
        process.StandardInput.Close();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token).WaitAsync(timeout, token);
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (await stdout, await stderr, process.ExitCode);
    }

    private async Task Wait(TimeSpan delay, CancellationToken token)
    {
        try
        {
            await _refresh.WaitAsync(delay, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private void Publish(ProviderSnapshot snapshot, ProviderSnapshot? argon = null)
    {
        argon ??= snapshot with { FiveHour = null, Weekly = null, Label = AntigravityUsageParser.ArgonGroup };
        if (snapshot == Current && argon == Argon)
        {
            return;
        }
        Current = snapshot;
        Argon = argon;
        Changed?.Invoke(snapshot);
    }

    public void Dispose() => _stop.Cancel();
}

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SqlAccountRestAPI.Core;

public class SqlAccountRecoveryOptions
{
    /// <summary>Recovery:Enabled. False keeps the behaviour from before self-recovery, including closing SQLACC.</summary>
    public bool Enabled { get; set; }
}

/// <summary>Marks the point where a write calls Save(): a lost session after it means the result is unknown.</summary>
public class SqlAccountWriteProgress
{
    public bool SaveStarted { get; private set; }
    public void BeforeSave() => SaveStarted = true;
}

/// <summary>
/// Owns the shared SQL Account session. With Recovery:Enabled, operations run concurrently through a shared gate;
/// a reset waits for them (at most 30 s), happens once per session generation, and is followed by a backoff when it fails.
/// Every wait is bounded; COM calls that may hang (probe, create, login, identity) run with a time limit.
/// </summary>
public class SqlAccountFactory : IDisposable
{
    public static readonly TimeSpan[] BackoffSchedule =
    {
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60),
    };
    /// <summary>Longest a request waits before it starts, and longest a reset waits for running operations.</summary>
    public static readonly TimeSpan ResetWaitLimit = TimeSpan.FromSeconds(30);
    /// <summary>Limit for the COM steps of a reset or login (create, log in, read identity).</summary>
    public static readonly TimeSpan ComCallLimit = TimeSpan.FromSeconds(60);
    /// <summary>Limit for IsLogin, as before.</summary>
    public static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(5);
    /// <summary>Limit for reading the database identity while holding the gate.</summary>
    public static readonly TimeSpan IdentityReadLimit = TimeSpan.FromSeconds(15);
    /// <summary>Longest wait for releasing an old app and for its owned SQLACC process to exit, before ending it.</summary>
    public static readonly TimeSpan LeftoverLimit = TimeSpan.FromSeconds(10);
    /// <summary>After ending a process, how long a hanging release gets to return.</summary>
    public static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(2);
    /// <summary>After the release has completed, how long an owned process gets to exit before it is ended.</summary>
    public static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);
    /// <summary>The leftover sweep runs about once a second, at most SweepRounds times (2 minutes).</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(1);
    public const int SweepRounds = 120;
    /// <summary>Dispose: at most this long for the release, and again for the process to become endable.</summary>
    public static readonly TimeSpan DisposeLimit = TimeSpan.FromSeconds(5);
    // Process start times and the clock come from different timers.
    private static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WaitSlice = TimeSpan.FromMilliseconds(50);

    private const string NothingSent = " Nothing was sent to SQL Account.";
    private const string MissingCredentialsMessage =
        "The login information in the credentials file is invalid or outdated. Please log in again to refresh your credentials.";
    private const string CompanyChangedMessage =
        "After reconnecting, SQL Account opened a different company. Nothing was read or written. Log in through /api/app/login to continue.";
    private const string CompanyChangedInUseMessage =
        "After reconnecting, SQL Account opened a different company in an SQL Account the API did not start. Nothing was read or written. Close SQL Account first, then log in through /api/app/login to continue.";
    private const string CompanyUnknownMessage =
        "The API cannot confirm which company SQL Account used. Log in through /api/app/login to continue." + NothingSent;
    private const string IdentityReadHangingMessage =
        "The SQL Account database read does not answer. Try again later, or log in through /api/app/login." + NothingSent;
    private const string NotRespondingMessage =
        "SQL Account is not responding. The API does not close an SQL Account that a person uses; close any SQL Account dialog or restart SQL Account, then try again." + NothingSent;
    private const string InUseMessage =
        "SQL Account is open in a program the API did not start, and its session does not work. The API does not log in there. Close SQL Account, then send the request again." + NothingSent;

    private readonly bool _enabled;
    private readonly ILogger _logger;
    private readonly ISqlAccountComHost _host;
    private readonly IRecoveryClock _clock;

    private readonly object _sync = new();
    private readonly AsyncLocal<int> _depth = new();
    private dynamic? _app = null;
    private int _generation;
    private int _active;
    private bool _resetting;
    private bool _lost;
    private string _lostReason = "";
    private int _failedResets;
    private DateTime _backoffUntil = DateTime.MinValue;
    // A new session counts as working only after it served one operation; until then a loss is a failed reset.
    private int _unconfirmedGeneration = -1;
    private bool _loginRequired;
    // SHA-256 hex of the database identity (the identity itself is a path and is never stored, logged or returned).
    // Persisted through the host so COMPANY_CHANGED also holds across an API restart.
    private string? _identity;
    private bool _storeLoaded;
    private int _identityTriedGeneration = -1;
    private bool _companyChanged;
    private string _companyChangedMessage = CompanyChangedMessage;
    // A COM attempt (reset or login) that passed its time limit and still runs; no new attempt starts meanwhile.
    private Task? _abandoned;
    // An IsLogin call or identity read that passed its time limit; the app counts as not responding meanwhile.
    private Task? _pendingProbe;
    private object? _pendingProbeApp;
    private bool _pendingIsIdentityRead;
    // The SQLACC process that the current app runs in, when this API started it (recovery on only); persisted.
    // It is recorded as soon as a create attempt starts it and kept until it has exited, so a failed attempt's
    // leftover is closed by the next Reset or ExplicitLogin. _attempt stops a late attempt overwriting a newer record.
    private SqlAccountProcessInfo? _appProcess;
    private bool _ownedLoaded;
    private int _attempt;
    // SQLACC processes this API started that did not exit after their app was released (on Windows they stay at a
    // "Closing SQL Account" dialog). Persisted with _appProcess; ended by the sweep once CheckEndable allows it.
    private readonly List<SqlAccountProcessInfo> _leftovers = new();
    private Task? _sweep;
    // True while the sweep ends a leftover; a reset or login waits for it (bounded) before it creates an app.
    private bool _sweepEnding;
    // Processes we started whose own session failed with a proven lost connection (W4, spec 4.2 window exception):
    // their window no longer protects them. Memory only, keyed on exact PID and start time.
    private readonly HashSet<(int Pid, DateTime Start)> _deadConnection = new();

    public SqlAccountFactory(
        SqlAccountRecoveryOptions? options = null,
        ILogger<SqlAccountFactory>? logger = null,
        ISqlAccountComHost? host = null,
        IRecoveryClock? clock = null)
    {
        _enabled = options?.Enabled ?? false;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _host = host ?? new SqlAccountComHost();
        _clock = clock ?? new SystemRecoveryClock();
    }

    public int Generation { get { lock (_sync) return _generation; } }

    public bool RecoveryEnabled => _enabled;

    public dynamic GetInstance(bool autoLogin = true)
    {
        if (!_enabled)
            return GetInstanceLegacy(autoLogin);

        if (_depth.Value > 0)
        {
            // Inside a guarded operation: never reset here, the caller owns the session.
            return _app ?? throw new SqlAccountRecoveryException(SqlAccountErrorCodes.DbConnectionLost, "There is no SQL Account session.");
        }

        // Outside a guarded operation: make sure a working session exists, then hand it out as before.
        Acquire();
        ReleaseGate();
        return _app!;
    }

    /// <summary>
    /// A read: recovers and retries once when the session is lost. Nested calls run as they are.
    /// retry: false is for a statement that may write (POST query that is not SELECT or WITH).
    /// </summary>
    public T Read<T>(Func<T> operation, bool retry = true)
    {
        if (!_enabled || _depth.Value > 0)
            return operation();

        for (var attempt = 0; ; attempt++)
        {
            var generation = Acquire();
            Exception lost;
            _depth.Value++;
            try
            {
                var result = operation();
                Confirm(generation);
                return result;
            }
            catch (Exception e) when (IsLost(e, out var proven))
            {
                lost = e;
                if (proven) ProveDeadConnection(_appProcess);
            }
            finally
            {
                _depth.Value--;
                ReleaseGate();
            }
            MarkLost(generation, "CONNECTION_LOST");
            if (!retry)
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.WriteResultUnknown,
                    "The connection to SQL Account was lost while running a statement that is not a SELECT. It may have run; check before sending it again.", lost);
            if (attempt > 0)
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.DbConnectionLost,
                    "The connection to the SQL Account database was lost.", lost);
        }
    }

    /// <summary>A write: one unit, never retried. The error code says whether Save() was reached.</summary>
    public T Write<T>(Func<SqlAccountWriteProgress, T> operation)
    {
        var progress = new SqlAccountWriteProgress();
        if (!_enabled || _depth.Value > 0)
            return operation(progress);

        var generation = Acquire();
        Exception lost;
        _depth.Value++;
        try
        {
            var result = operation(progress);
            Confirm(generation);
            return result;
        }
        catch (Exception e) when (IsLost(e, out var proven))
        {
            lost = e;
            if (proven) ProveDeadConnection(_appProcess);
        }
        finally
        {
            _depth.Value--;
            ReleaseGate();
        }
        MarkLost(generation, "CONNECTION_LOST");
        throw progress.SaveStarted
            ? new SqlAccountRecoveryException(SqlAccountErrorCodes.WriteResultUnknown,
                "The connection to SQL Account was lost during or after saving. Check whether the document exists before sending it again.", lost)
            : new SqlAccountRecoveryException(SqlAccountErrorCodes.WriteNotSaved,
                "The connection to SQL Account was lost before saving. Nothing was saved; the request can be sent again.", lost);
    }

    /// <summary>
    /// POST /api/app/login with recovery on. Works from every state (lost, dead COM, login required, company changed,
    /// backoff). A healthy session is logged out first; a lost or dead one is dropped without Logout().
    /// On failure the old baseline identity and the blocking flags are kept. COM steps are time-limited.
    /// </summary>
    public void ExplicitLogin(string username, string password)
    {
        if (_depth.Value > 0)
            throw new InvalidOperationException("Cannot log in from inside another SQL Account operation.");

        lock (_sync)
        {
            WaitWhileResetting(_clock.UtcNow + ResetWaitLimit);
            ThrowIfAbandonedAttemptRunning();
            _resetting = true;
        }
        try
        {
            if (!WaitForOperations())
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.RecoveryInProgress,
                    "Other SQL Account requests did not finish within 30 seconds. Nothing was changed; try again.");

            EnsureOwnedLoaded();
            var old = (object?)_app;
            bool lost;
            lock (_sync) lost = _lost || (old != null && IsIdentityReadPending(old));
            var logoutFirst = false;
            if (old != null && !lost)
            {
                var probe = ProbeSession(old);
                if (probe == SqlAccountProbeResult.NotResponding)
                    throw new SqlAccountRecoveryException(SqlAccountErrorCodes.SqlAccountNotResponding, NotRespondingMessage);
                logoutFirst = probe == SqlAccountProbeResult.Ok;
            }

            if (old != null)
            {
                // From here the old session is gone, whatever happens next; a later automatic reset still checks the baseline.
                lock (_sync)
                {
                    _app = null;
                    if (!_lost) { _lost = true; _lostReason = "EXPLICIT_LOGIN"; }
                }
            }

            if (logoutFirst)
                RunComBounded(() => { try { _host.Logout(old!); } catch { } return true; });
            CloseLeftover(old, "EXPLICIT_LOGIN");

            WaitForSweepEnd();
            var before = TrySnapshot();
            var callStart = _clock.UtcNow;
            int attempt;
            lock (_sync) attempt = ++_attempt;
            var (app, identity, _) = RunComBounded(
                () => CreateAndLogin(username, password, allowUnreadableIdentity: true, automatic: false, before, callStart, attempt),
                r => _host.Release(r.app), before, callStart);

            lock (_sync)
            {
                _app = app;
                _generation++;
                _identity = identity;
                _identityTriedGeneration = identity == null ? -1 : _generation;
                _storeLoaded = true;
                // Replaced under the lock so a late identity read of an older generation cannot overwrite it.
                if (identity != null) SaveStoredHash(identity); else ClearStoredHash();
                _companyChanged = false;
                _lost = false;
                _loginRequired = false;
                _failedResets = 0;
                _unconfirmedGeneration = -1;
                _backoffUntil = DateTime.MinValue;
            }
        }
        finally
        {
            lock (_sync)
            {
                _resetting = false;
                Monitor.PulseAll(_sync);
            }
        }
    }

    /// <summary>
    /// Enters the shared gate with a working session and returns its generation. One deadline covers every wait:
    /// a request that waited longer than ResetWaitLimit in total does not start.
    /// </summary>
    private int Acquire()
    {
        var deadline = _clock.UtcNow + ResetWaitLimit;
        var resetDone = false;
        while (true)
        {
            object? app = null;
            int generation = 0;
            bool needReset;
            lock (_sync)
            {
                WaitWhileResetting(deadline);
                if (_companyChanged)
                    throw new SqlAccountRecoveryException(SqlAccountErrorCodes.CompanyChanged, _companyChangedMessage);
                if (_loginRequired)
                    throw new SqlAccountRecoveryException(SqlAccountErrorCodes.LoginRequired,
                        "Automatic login to SQL Account is stopped. Log in through /api/app/login." + NothingSent);
                needReset = _app == null || _lost;
                if (needReset)
                {
                    if (resetDone)
                        throw new SqlAccountRecoveryException(SqlAccountErrorCodes.DbConnectionLost,
                            "The SQL Account session was lost again right after reconnecting." + NothingSent);
                    var now = _clock.UtcNow;
                    if (now < _backoffUntil)
                        throw new SqlAccountRecoveryException(SqlAccountErrorCodes.RecoveryBackoff,
                            $"Reconnecting to SQL Account failed; the next attempt is in {Math.Ceiling((_backoffUntil - now).TotalSeconds)} seconds." + NothingSent);
                    ThrowIfAbandonedAttemptRunning();
                    _resetting = true;
                }
                else
                {
                    _active++;
                    app = _app;
                    generation = _generation;
                }
            }

            if (needReset)
            {
                Reset();
                resetDone = true;
                continue;
            }

            var probe = ProbeSession(app!);
            if (probe == SqlAccountProbeResult.Ok && !CaptureIdentityOnce(app!, generation))
                probe = SqlAccountProbeResult.NotResponding;
            if (probe == SqlAccountProbeResult.Ok)
            {
                if (_clock.UtcNow > deadline)
                {
                    ReleaseGate();
                    throw new SqlAccountRecoveryException(SqlAccountErrorCodes.RecoveryInProgress,
                        "The request waited more than 30 seconds for SQL Account and was not started." + NothingSent);
                }
                return generation;
            }

            ReleaseGate();
            if (probe == SqlAccountProbeResult.NotResponding)
            {
                bool identityRead;
                lock (_sync) identityRead = IsIdentityReadPending(app!);
                // Decision Q1: never close SQL Account that a person may be using. Level 2 (story 2.5) may handle this.
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.SqlAccountNotResponding,
                    identityRead ? IdentityReadHangingMessage : NotRespondingMessage);
            }
            MarkLost(generation, probe == SqlAccountProbeResult.LoggedOut ? "LOGGED_OUT" : "COM_FAILED");
            if (resetDone)
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.DbConnectionLost,
                    "SQL Account still reports the session as lost after reconnecting." + NothingSent);
        }
    }

    /// <summary>Level 1 reset. The caller has set _resetting.</summary>
    private void Reset()
    {
        string reason;
        string? baseline;
        bool lostSession;
        lock (_sync)
        {
            lostSession = _lost;
            reason = _lost ? _lostReason : "NO_SESSION";
            baseline = _identity;
        }
        var stopwatch = Stopwatch.StartNew();
        var result = "failed";
        var level = 1;
        try
        {
            if (!WaitForOperations())
            {
                // A hung operation keeps the gate: count a failed reset so later requests fail fast instead of each waiting 30 s.
                result = "timeout";
                lock (_sync) EnterBackoff();
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.DbConnectionLost,
                    "Reconnecting to SQL Account was given up: other requests did not finish within 30 seconds." + NothingSent);
            }

            // Drop the old app: release it off-thread and close its SQLACC process if this API started it (level 2).
            EnsureOwnedLoaded();
            var old = (object?)_app;
            _app = null;
            try
            {
                if (CloseLeftover(old, "RESET")) level = 2;
            }
            catch (SqlAccountRecoveryException)
            {
                result = "release_hanging";
                lock (_sync) EnterBackoff();
                throw;
            }

            if (lostSession && baseline == null)
            {
                // Without the identity of the lost session a reset could silently move writes to another company.
                result = "identity_unknown";
                lock (_sync) _loginRequired = true;
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.LoginRequired,
                    "The SQL Account session was lost and the API cannot confirm which company it used. Log in through /api/app/login to continue." + NothingSent);
            }

            bool loadStore;
            lock (_sync) loadStore = baseline == null && !_storeLoaded;
            if (loadStore)
            {
                string? stored;
                try { stored = _host.LoadIdentityHash(); }
                catch { stored = ""; }
                if (stored != null && !IsValidHash(stored))
                {
                    // A store that exists but cannot be trusted is not the same as no store.
                    result = "identity_store_unreadable";
                    lock (_sync) _loginRequired = true;
                    throw new SqlAccountRecoveryException(SqlAccountErrorCodes.LoginRequired, CompanyUnknownMessage);
                }
                baseline = stored?.ToLowerInvariant();
                lock (_sync)
                {
                    _storeLoaded = true;
                    _identity = baseline;
                }
            }

            var credentials = _host.LoadCredentials();
            if (credentials.Count < 2)
            {
                result = "login_required";
                lock (_sync) _loginRequired = true;
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.LoginRequired, MissingCredentialsMessage + NothingSent);
            }

            (object app, string? identity, SqlAccountProcessInfo? started) created;
            WaitForSweepEnd();
            var before = TrySnapshot();
            var callStart = _clock.UtcNow;
            int attempt;
            lock (_sync) attempt = ++_attempt;
            try
            {
                // With a baseline the identity must be read and match; without one (first start) an unreadable identity is accepted.
                created = RunComBounded(
                    () => CreateAndLogin(credentials[0], credentials[1], allowUnreadableIdentity: baseline == null, automatic: true, before, callStart, attempt),
                    r => _host.Release(r.app), before, callStart);
            }
            catch (InUseException e)
            {
                result = "in_use";
                lock (_sync) EnterBackoff();
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.SqlAccountInUse, InUseMessage, e.InnerException);
            }
            catch (SqlAccountRecoveryException)
            {
                // Abandoned after ComCallLimit; no new attempt starts while it still runs.
                result = "abandoned";
                lock (_sync) EnterBackoff();
                throw;
            }
            catch (Exception e) when (SqlAccountSessionClassifier.IsWrongPassword(e))
            {
                result = "login_required";
                lock (_sync) _loginRequired = true;
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.LoginRequired,
                    "SQL Account refused the stored login. Automatic login is stopped until someone logs in through /api/app/login." + NothingSent, e);
            }

            if (baseline != null && created.identity != baseline)
            {
                if (created.started == null) ReleaseInBackground(created.app);
                else { try { if (CloseLeftover(created.app, "COMPANY_CHANGED")) level = 2; } catch { } }
                result = "company_changed";
                var message = created.started == null ? CompanyChangedInUseMessage : CompanyChangedMessage;
                lock (_sync) { _companyChanged = true; _companyChangedMessage = message; }
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.CompanyChanged, message);
            }

            lock (_sync)
            {
                _app = created.app;
                _generation++;
                _identity = created.identity;
                _identityTriedGeneration = created.identity == null ? -1 : _generation;
                if (baseline == null && created.identity != null) SaveStoredHash(created.identity);
                _lost = false;
                _backoffUntil = DateTime.MinValue;
                _unconfirmedGeneration = _generation;
            }
            result = "ok";
        }
        catch (SqlAccountRecoveryException)
        {
            throw;
        }
        catch (Exception e)
        {
            TimeSpan delay;
            lock (_sync) delay = EnterBackoff();
            throw new SqlAccountRecoveryException(SqlAccountErrorCodes.DbConnectionLost,
                $"Reconnecting to SQL Account failed; the next attempt is in {delay.TotalSeconds:0} seconds." + NothingSent, e);
        }
        finally
        {
            lock (_sync)
            {
                _resetting = false;
                Monitor.PulseAll(_sync);
            }
            _logger.LogWarning(
                "SQL Account session reset: reason={Reason} level={Level} result={Result} durationMs={DurationMs}",
                reason, level, result, stopwatch.ElapsedMilliseconds);
        }
    }

    /// <summary>Signals that an automatic reset landed in an SQLACC the API did not start and cannot use.</summary>
    private sealed class InUseException : Exception
    {
        public InUseException(Exception? inner = null) : base("SQL Account in use", inner) { }
    }

    /// <summary>
    /// Creates an app, logs in and reads the database identity. With allowUnreadableIdentity, an identity read that
    /// fails for another reason than a lost session is replaced by a small check read and the identity is null.
    /// The SQLACC process lists before and after CreateApp decide whether this API started the process; if so it is
    /// recorded at once, so it is closed later even when this attempt fails.
    /// automatic (reset only): in a process this API did not start, never call Login; use the session only when it
    /// is logged in and the identity can be read, otherwise InUseException.
    /// Releases the app itself when a step fails.
    /// </summary>
    private (object app, string? identity, SqlAccountProcessInfo? started) CreateAndLogin(string username, string password,
        bool allowUnreadableIdentity, bool automatic, IReadOnlyList<SqlAccountProcessInfo>? before, DateTime callStart, int attempt)
    {
        object app = _host.CreateApp();
        SqlAccountProcessInfo? owned = null;
        try
        {
            var after = before == null ? null : SnapshotWithRetry();
            owned = FindStarted(before, after, callStart) ?? TakeAttachedLeftover(before, after);
            if (owned != null)
                lock (_sync)
                    if (attempt == _attempt) { _appProcess = owned; PersistOwned(); }
            if (automatic && owned == null)
            {
                // A person's SQL Account may be open here: a Login could crash it (story 1.1).
                if (!_host.IsLogin(app)) throw new InUseException();
                try { return (app, HashIdentity(_host.ReadDatabaseIdentity(app)), null); }
                catch (Exception e) { throw new InUseException(e); }
            }
            // Explicit login in a process we started: with a remembered company password SQL Account is already
            // logged in and accepts any Login without checking it. Log out first so the given login is really
            // checked, and require IsLogin afterwards. Not in the automatic reset: there the stored login may only
            // work today thanks to the remembered password, and recovery must not start failing because of W3.
            var checkLogin = !automatic && owned != null;
            if (checkLogin && _host.IsLogin(app))
            {
                try { _host.Logout(app); }
                catch (Exception e) when (!SqlAccountSessionClassifier.IsSessionLost(e))
                {
                    throw new InvalidOperationException(
                        "SQL Account was already logged in and could not be logged out, so the login could not be checked. Nothing was stored.", e);
                }
            }
            _host.Login(app, username, password);
            if (checkLogin && !_host.IsLogin(app))
                throw new InvalidOperationException("SQL Account did not accept the user name or password. Nothing was stored.");
            try
            {
                return (app, HashIdentity(_host.ReadDatabaseIdentity(app)), owned);
            }
            catch (Exception e) when (allowUnreadableIdentity && !SqlAccountSessionClassifier.IsSessionLost(e))
            {
                _host.VerifyConnection(app);
                return (app, null, owned);
            }
        }
        catch (Exception e)
        {
            // Login or identity read in a process we started failed as a lost connection: proof for that process.
            if (SqlAccountSessionClassifier.IsDatabaseConnectionLost(e)) ProveDeadConnection(owned);
            try { _host.Release(app); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Runs COM steps on a thread-pool (MTA) thread, as the probe does, and waits at most ComCallLimit on the injected clock.
    /// A hung call cannot be cancelled: the attempt is abandoned, no new attempt starts while it runs, and a late
    /// result is released, never installed.
    /// </summary>
    private T RunComBounded<T>(Func<T> work, Action<T>? releaseLate = null,
        IReadOnlyList<SqlAccountProcessInfo>? before = null, DateTime callStart = default)
    {
        var task = Task.Run(work);
        if (!WaitBounded(task, ComCallLimit))
        {
            lock (_sync) _abandoned = task;
            task.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion) { try { releaseLate?.Invoke(t.Result); } catch { } }
                else _ = t.Exception;
                lock (_sync) if (_abandoned == t) _abandoned = null;
            }, TaskScheduler.Default);
            // A process this attempt started (owned by the same checks) and showing no window would block recovery
            // for ever: end it. With a window (e.g. a "cannot connect" dialog) a person must see it, so leave it.
            var started = FindStarted(before, TrySnapshot(), callStart);
            if (started != null)
            {
                if (TryEndOwned(started, "ABANDONED_ATTEMPT")) ForgetIfRecorded(started);
                else lock (_sync) { _appProcess = started; PersistOwned(); }    // a restarted API still knows it
            }
            throw new SqlAccountRecoveryException(SqlAccountErrorCodes.SqlAccountNotResponding,
                "SQL Account did not answer while logging in; the attempt was abandoned. Close any SQL Account dialog, then try again." + NothingSent);
        }
        return task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Releases an app without blocking the state machine. While the release still runs it counts as the abandoned
    /// attempt, so no new reset or login starts on top of a hung proxy. Call with _resetting set (no attempt running).
    /// </summary>
    private void ReleaseInBackground(object? app)
    {
        if (app == null) return;
        var task = Task.Run(() => { try { _host.Release(app); } catch { } });
        if (task.Wait(WaitSlice)) return;   // a normal release is instant; only a hanging one counts
        lock (_sync) if (!task.IsCompleted) _abandoned = task;
        task.ContinueWith(t => { lock (_sync) if (_abandoned == t) _abandoned = null; }, TaskScheduler.Default);
    }

    /// <summary>IsLogin with a time limit. While an earlier probe of the same app still hangs, answers NotResponding at once.</summary>
    private SqlAccountProbeResult ProbeSession(object app)
    {
        lock (_sync)
        {
            if (_pendingProbe != null && !_pendingProbe.IsCompleted && ReferenceEquals(_pendingProbeApp, app))
                return SqlAccountProbeResult.NotResponding;
        }
        var task = Task.Run(() => _host.IsLogin(app));
        if (!WaitBounded(task, ProbeLimit))
        {
            lock (_sync)
            {
                _pendingProbe = task;
                _pendingProbeApp = app;
                _pendingIsIdentityRead = false;
            }
            task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return SqlAccountProbeResult.NotResponding;
        }
        if (task.IsFaulted) { _ = task.Exception; return SqlAccountProbeResult.Failed; }
        return task.Result ? SqlAccountProbeResult.Ok : SqlAccountProbeResult.LoggedOut;
    }

    /// <summary>Waits for a task, at most the limit measured on the injected clock.</summary>
    private bool WaitBounded(Task task, TimeSpan limit)
    {
        var deadline = _clock.UtcNow + limit;
        while (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(WaitSlice))
        {
            if (_clock.UtcNow >= deadline)
                return false;
        }
        return true;
    }

    /// <summary>Call inside lock(_sync).</summary>
    private void ThrowIfAbandonedAttemptRunning()
    {
        if (_abandoned != null && !_abandoned.IsCompleted)
            throw new SqlAccountRecoveryException(SqlAccountErrorCodes.SqlAccountNotResponding,
                "An earlier login to SQL Account is still hanging. Close any SQL Account dialog, then try again." + NothingSent);
    }

    /// <summary>Call inside lock(_sync). Waits for a running reset or login, at most until the deadline.</summary>
    private void WaitWhileResetting(DateTime deadline)
    {
        while (_resetting)
        {
            if (_clock.UtcNow >= deadline)
                throw new SqlAccountRecoveryException(SqlAccountErrorCodes.RecoveryInProgress,
                    "Reconnecting to SQL Account is taking too long; try again." + NothingSent);
            Monitor.Wait(_sync, WaitSlice);
        }
    }

    /// <summary>Call inside lock(_sync). Counts a failed reset and starts the next backoff period.</summary>
    private TimeSpan EnterBackoff()
    {
        var delay = BackoffSchedule[Math.Min(_failedResets, BackoffSchedule.Length - 1)];
        _failedResets++;
        _backoffUntil = _clock.UtcNow + delay;
        _unconfirmedGeneration = -1;
        return delay;
    }

    /// <summary>With _resetting set, waits until no operation holds the gate. False after 30 s.</summary>
    private bool WaitForOperations()
    {
        lock (_sync)
        {
            var deadline = _clock.UtcNow + ResetWaitLimit;
            while (_active > 0)
            {
                if (_clock.UtcNow >= deadline)
                    return false;
                Monitor.Wait(_sync, WaitSlice);
            }
            return true;
        }
    }

    /// <summary>
    /// Captures the identity once per generation when none is known (e.g. it could not be read at login), within
    /// IdentityReadLimit. False when the read hangs: the app then counts as not responding until the read ends.
    /// </summary>
    private bool CaptureIdentityOnce(object app, int generation)
    {
        lock (_sync)
        {
            if (_identity != null || _identityTriedGeneration == generation) return true;
            _identityTriedGeneration = generation;
        }
        // The task stores the identity itself, so a late read still sets it if no reset or login happened meanwhile.
        var task = Task.Run(() =>
        {
            var identity = HashIdentity(_host.ReadDatabaseIdentity(app));
            lock (_sync)
            {
                if (_identity != null || _generation != generation) return;
                _identity = identity;
                SaveStoredHash(identity);
            }
        });
        if (!WaitBounded(task, IdentityReadLimit))
        {
            // Not a lost session: the database may only be slow. The explicit login may drop this app.
            lock (_sync)
            {
                _pendingProbe = task;
                _pendingProbeApp = app;
                _pendingIsIdentityRead = true;
            }
            task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return false;
        }
        if (task.IsFaulted) _ = task.Exception;
        return true;
    }

    private IReadOnlyList<SqlAccountProcessInfo>? TrySnapshot()
    {
        try { return _host.GetSqlAccountProcesses(); }
        catch { return null; }
    }

    // An unknown start time matches by PID only, so it never looks new (before/after) nor gone.
    private static bool SameProcess(SqlAccountProcessInfo a, SqlAccountProcessInfo b) =>
        a.Pid == b.Pid && (a.StartTimeUtc == null || b.StartTimeUtc == null || a.StartTimeUtc == b.StartTimeUtc);

    /// <summary>
    /// The process this API's CreateApp started: exactly one new SQLACC, with a known start time not before the call.
    /// Login is allowed there. Ending it also needs the same session and no window (TryEndOwned).
    /// Anything else, or lists that cannot be read: null.
    /// </summary>
    private static SqlAccountProcessInfo? FindStarted(IReadOnlyList<SqlAccountProcessInfo>? before,
        IReadOnlyList<SqlAccountProcessInfo>? after, DateTime callStart)
    {
        if (before == null || after == null) return null;
        var fresh = after.Where(a => !before.Any(b => SameProcess(a, b))).ToList();
        return fresh.Count == 1 && fresh[0].StartTimeUtc is { } start && start >= callStart - StartTolerance ? fresh[0] : null;
    }

    private void ForgetIfRecorded(SqlAccountProcessInfo process)
    {
        lock (_sync)
        {
            var removed = false;
            if (_appProcess != null && Exact(_appProcess, process)) { _appProcess = null; removed = true; }
            if (_leftovers.RemoveAll(p => Exact(p, process)) > 0) removed = true;
            if (process.StartTimeUtc is { } start) _deadConnection.Remove((process.Pid, start));
            if (removed) PersistOwned();    // nothing of ours changed: leave the record (maybe another API's) alone
        }
    }

    private static bool Exact(SqlAccountProcessInfo a, SqlAccountProcessInfo b) =>
        a.Pid == b.Pid && a.StartTimeUtc == b.StartTimeUtc;

    private void KeepAsLeftover(SqlAccountProcessInfo process)
    {
        lock (_sync)
        {
            if (_appProcess != null && Exact(_appProcess, process)) _appProcess = null;
            if (!_leftovers.Any(p => Exact(p, process))) _leftovers.Add(process);
            PersistOwned();
        }
    }

    /// <summary>
    /// No new process appeared and the only SQLACC running is one of our leftovers: the new app attached to it, so it
    /// counts as started by us again and leaves the list.
    /// </summary>
    private SqlAccountProcessInfo? TakeAttachedLeftover(IReadOnlyList<SqlAccountProcessInfo>? before,
        IReadOnlyList<SqlAccountProcessInfo>? after)
    {
        if (before == null || after == null || after.Count != 1 || after.Any(a => !before.Any(b => SameProcess(a, b))))
            return null;
        lock (_sync)
        {
            var match = _leftovers.FirstOrDefault(p => Exact(p, after[0]));
            if (match != null) _leftovers.Remove(match);
            return match;
        }
    }

    /// <summary>
    /// One pass over the leftovers: ends each one CheckEndable allows, drops those that are gone, keeps the rest.
    /// Never the current app's process. Process calls run outside _sync. True when one was ended.
    /// </summary>
    private bool EndLeftovers(string reason, bool sweep = false)
    {
        List<SqlAccountProcessInfo> pending;
        lock (_sync)
            pending = _leftovers.Where(p => _appProcess == null || !Exact(p, _appProcess)).ToList();
        var ended = false;
        foreach (var process in pending)
        {
            var why = CheckEndable(process);
            var gone = why == "not_found";
            if (why == null)
            {
                if (sweep)
                {
                    // The list was read before slow process calls: a reset may have started since and attached to
                    // this process. Stop the pass unless it is still a leftover and no reset or login runs.
                    lock (_sync)
                    {
                        if (_resetting || !_leftovers.Any(p => Exact(p, process))
                            || (_appProcess != null && Exact(_appProcess, process)))
                            return ended;
                        _sweepEnding = true;
                    }
                }
                try
                {
                    if (TryEndOwned(process, reason)) { ended = true; gone = true; }
                }
                finally
                {
                    if (sweep) lock (_sync) { _sweepEnding = false; Monitor.PulseAll(_sync); }
                }
            }
            if (gone) ForgetIfRecorded(process);
        }
        return ended;
    }

    /// <summary>
    /// Called with _resetting set (so no new sweep end step starts): waits, at most KillGrace, for a sweep end step
    /// already running, so a new app cannot attach to a process that is being ended.
    /// </summary>
    private void WaitForSweepEnd()
    {
        lock (_sync)
        {
            var deadline = _clock.UtcNow + KillGrace;
            while (_sweepEnding && _clock.UtcNow < deadline)
                Monitor.Wait(_sync, WaitSlice);
        }
    }

    /// <summary>
    /// Starts the background sweep unless one runs or nothing is left: about once a second, at most SweepRounds
    /// rounds, it ends leftovers that have become endable. It pauses while a reset or login runs.
    /// </summary>
    private void StartSweep()
    {
        lock (_sync)
        {
            if (_leftovers.Count == 0 || (_sweep != null && !_sweep.IsCompleted)) return;
            _sweep = Task.Run(() =>
            {
                try
                {
                    for (var round = 0; round < SweepRounds; round++)
                    {
                        _clock.Sleep(SweepInterval);
                        bool busy;
                        lock (_sync)
                        {
                            if (_leftovers.Count == 0) return;
                            busy = _resetting;
                        }
                        if (!busy) EndLeftovers("SWEEP", sweep: true);
                    }
                }
                catch { }
            });
        }
    }

    /// <summary>
    /// Drops an old app: releases it off-thread and waits at most LeftoverLimit for the release and, when owned, for
    /// its process to exit. A still-running owned process is ended after a re-check. Returns true when a process was
    /// ended. A release that still hangs becomes the abandoned attempt and stops the caller (SQLACC_NOT_RESPONDING).
    /// Call with _resetting set and the gate drained.
    /// </summary>
    private bool CloseLeftover(object? oldApp, string reason)
    {
        var owned = _appProcess;
        var release = oldApp == null ? Task.CompletedTask : Task.Run(() => { try { _host.Release(oldApp); } catch { } });
        bool Exited() => owned == null || TrySnapshot() is { } now && !now.Any(p => SameProcess(p, owned));
        // After the release, wait only for a process we could end; one that is gone or may not be ended needs no wait.
        // An unreadable list keeps the bounded wait.
        // At most LeftoverLimit for the release; once it has completed, at most ExitGrace for the process to exit.
        WaitUntil(_clock.UtcNow + LeftoverLimit, () => release.IsCompleted, release);
        if (release.IsCompleted && owned != null)
            WaitUntil(_clock.UtcNow + ExitGrace, () => CheckEndable(owned) is { } why && why != "unreadable", release);

        var ended = false;
        if (owned != null && CheckEndable(owned) == null)
            ended = TryEndOwned(owned, reason);
        if (!release.IsCompleted)
            WaitUntil(_clock.UtcNow + KillGrace, () => release.IsCompleted, release);
        if (owned != null)
        {
            if (Exited()) ForgetIfRecorded(owned);
            else KeepAsLeftover(owned);    // e.g. still showing its window: the sweep ends it once it is allowed
        }
        if (EndLeftovers(reason)) ended = true;
        StartSweep();

        if (!release.IsCompleted)
        {
            lock (_sync) _abandoned = release;
            release.ContinueWith(t => { lock (_sync) if (_abandoned == t) _abandoned = null; }, TaskScheduler.Default);
            throw new SqlAccountRecoveryException(SqlAccountErrorCodes.SqlAccountNotResponding,
                "Releasing the old SQL Account session does not finish, and the API may not close that SQL Account. Close SQL Account, then try again." + NothingSent);
        }
        return ended;
    }

    private void WaitUntil(DateTime deadline, Func<bool> done, Task release)
    {
        while (!done() && _clock.UtcNow < deadline)
        {
            if (release.IsCompleted) Thread.Sleep(WaitSlice);
            else release.Wait(WaitSlice);
        }
    }

    /// <summary>
    /// Ends an owned process only after a re-check right before: same PID and start time, same session as the API,
    /// no visible window. Never by name. One log line: reason code and result.
    /// </summary>
    private bool TryEndOwned(SqlAccountProcessInfo owned, string reason)
    {
        if (IsProvenDead(owned)) reason = "DEAD_CONNECTION";
        var result = CheckEndable(owned);
        if (result == null)
        {
            try { _host.EndProcess(owned.Pid, owned.StartTimeUtc!.Value); result = "ended"; }
            catch { result = "end_failed"; }
        }
        _logger.LogWarning("SQL Account process end: reason={Reason} result={Result}", reason, result);
        return result == "ended";
    }

    /// <summary>
    /// Null when the process may be ended now: running with the exact PID and start time, in the API's session, no
    /// window. Otherwise why not: unreadable (list or session), not_found (gone), other_session, has_window.
    /// </summary>
    private string? CheckEndable(SqlAccountProcessInfo owned)
    {
        if (owned.StartTimeUtc == null) return "not_found";
        var now = TrySnapshot();
        if (now == null) return "unreadable";
        var current = now.FirstOrDefault(p => p.Pid == owned.Pid && p.StartTimeUtc == owned.StartTimeUtc);
        if (current == null) return "not_found";
        int session;
        try { session = _host.CurrentSessionId; } catch { return "unreadable"; }
        if (current.SessionId != session) return "other_session";
        // In session 0 (API as a service) nobody can see a window, so it does not protect the process.
        // Nor does it protect a process we started whose own session proved the connection lost (W4).
        return current.HasWindow && session != 0 && !IsProvenDead(owned) ? "has_window" : null;
    }

    // Retries the list after CreateApp for about a second (real time), so one failed read does not lose ownership.
    private IReadOnlyList<SqlAccountProcessInfo>? SnapshotWithRetry()
    {
        for (var i = 0; ; i++)
        {
            var now = TrySnapshot();
            if (now != null || i >= 20) return now;
            Thread.Sleep(WaitSlice);
        }
    }

    /// <summary>Loads the owned-process record once (recovery on only); unreadable or corrupt means not owned.</summary>
    private void EnsureOwnedLoaded()
    {
        if (_ownedLoaded) return;
        _ownedLoaded = true;
        if (_app != null) return;
        try
        {
            // "2|apiPid:apiStartTicks|pid:startTicks;...". Adopted only when the API that wrote it is no longer running
            // (another API instance may still use those SQLACC); unknown counts as running. Old or malformed: not owned.
            // Every entry becomes a leftover: the next reset, login or sweep ends it once CheckEndable allows it.
            var parts = _host.LoadOwnedProcess()?.Split('|');
            if (parts is not { Length: 3 } || parts[0] != "2" || !TryPidTicks(parts[1], out var apiPid, out var apiStart))
                return;
            var entries = new List<SqlAccountProcessInfo>();
            foreach (var entry in parts[2].Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!TryPidTicks(entry, out var pid, out var start)) return;
                entries.Add(new SqlAccountProcessInfo(pid, start, _host.CurrentSessionId, false));
            }
            var self = _host.ApiProcess;
            var mine = self.Pid == apiPid && self.StartTimeUtc == apiStart;
            if (mine || _host.IsProcessRunning(apiPid, apiStart) == false)
                lock (_sync) _leftovers.AddRange(entries.Where(e => !_leftovers.Any(p => Exact(p, e))));
        }
        catch { }
    }

    private static bool TryPidTicks(string text, out int pid, out DateTime start)
    {
        var parts = text.Split(':');
        start = default;
        pid = 0;
        return parts.Length == 2 && int.TryParse(parts[0], out pid) && TryTicks(parts[1], out start);
    }

    private static bool TryTicks(string text, out DateTime value)
    {
        value = default;
        if (!long.TryParse(text, out var ticks) || ticks <= 0 || ticks > DateTime.MaxValue.Ticks) return false;
        value = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }

    /// <summary>Call inside lock(_sync). Saves _appProcess and the leftovers, or clears the record; failures only warn.</summary>
    private void PersistOwned()
    {
        try
        {
            var all = _leftovers.ToList();
            if (_appProcess != null && !all.Any(p => Exact(p, _appProcess))) all.Insert(0, _appProcess);
            if (all.Count == 0) { _host.ClearOwnedProcess(); return; }
            var api = _host.ApiProcess;
            _host.SaveOwnedProcess($"2|{api.Pid}:{api.StartTimeUtc.Ticks}|"
                + string.Join(";", all.Select(p => $"{p.Pid}:{p.StartTimeUtc!.Value.Ticks}")));
        }
        catch (Exception e) { _logger.LogWarning("Could not store the owned SQL Account process record: {Error}", e.GetType().Name); }
    }

    /// <summary>
    /// Inside the gate (exception filter of Read and Write). A lost-session error counts as lost. A bare
    /// COMException 0x8000FFFF gets one small check read on the same app, off-thread, within ProbeLimit: it fails as
    /// lost or does not answer = lost; it works or fails otherwise = not lost, and the original error goes out as today.
    /// proven (W4): the error itself, or the check read, carries a lost-connection text. A lost COM link or a check
    /// that timed out counts as lost but is no proof.
    /// </summary>
    private bool IsLost(Exception e, out bool proven)
    {
        proven = false;
        if (SqlAccountSessionClassifier.IsSessionLost(e))
        {
            proven = SqlAccountSessionClassifier.IsDatabaseConnectionLost(e);
            return true;
        }
        if (!SqlAccountSessionClassifier.HasGenericComFailure(e)) return false;
        var app = (object?)_app;
        if (app == null) return false;
        var check = Task.Run(() => _host.VerifyConnection(app));
        if (!WaitBounded(check, ProbeLimit))
        {
            check.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return true;
        }
        var checkLost = check.IsFaulted && SqlAccountSessionClassifier.IsSessionLost(check.Exception);
        proven = checkLost && SqlAccountSessionClassifier.IsDatabaseConnectionLost(check.Exception);
        return checkLost;
    }

    /// <summary>Records proof for a process we started (null: not ours, nothing recorded).</summary>
    private void ProveDeadConnection(SqlAccountProcessInfo? process)
    {
        if (process?.StartTimeUtc is not { } start) return;
        lock (_sync) _deadConnection.Add((process.Pid, start));
    }

    private bool IsProvenDead(SqlAccountProcessInfo process)
    {
        if (process.StartTimeUtc is not { } start) return false;
        lock (_sync) return _deadConnection.Contains((process.Pid, start));
    }

    /// <summary>Call inside lock(_sync).</summary>
    private bool IsIdentityReadPending(object app) =>
        _pendingIsIdentityRead && _pendingProbe != null && !_pendingProbe.IsCompleted && ReferenceEquals(_pendingProbeApp, app);

    public static string HashIdentity(string identity) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();

    private static bool IsValidHash(string value) =>
        value.Length == 64 && value.All(c => Uri.IsHexDigit(c));

    /// <summary>A failed save never fails the request; the warning names no path.</summary>
    private void SaveStoredHash(string hash)
    {
        try { _host.SaveIdentityHash(hash); }
        catch (Exception e) { _logger.LogWarning("Could not store the company identity hash: {Error}", e.GetType().Name); }
    }

    private void ClearStoredHash()
    {
        try { _host.ClearIdentityHash(); }
        catch (Exception e) { _logger.LogWarning("Could not remove the stored company identity hash: {Error}", e.GetType().Name); }
    }

    /// <summary>The session of this generation served an operation: the reset that made it really worked.</summary>
    private void Confirm(int generation)
    {
        lock (_sync)
        {
            if (generation != _unconfirmedGeneration) return;
            _unconfirmedGeneration = -1;
            _failedResets = 0;
        }
    }

    private void ReleaseGate()
    {
        lock (_sync)
        {
            _active--;
            Monitor.PulseAll(_sync);
        }
    }

    /// <summary>Marks a generation lost once. A loss before the new session served anything counts as a failed reset.</summary>
    private void MarkLost(int generation, string reason)
    {
        lock (_sync)
        {
            if (generation != _generation || _lost) return;
            _lost = true;
            _lostReason = reason;
            if (generation == _unconfirmedGeneration)
                EnterBackoff();
        }
    }

    /// <summary>Behaviour before self-recovery (Recovery:Enabled false): closes every SQLACC process on a hang or logout.</summary>
    private dynamic GetInstanceLegacy(bool autoLogin)
    {
        if (_app != null)
        {
            try
            {
                if (_host.Probe(_app) != SqlAccountProbeResult.Ok)
                    throw new Exception();
                return _app;
            }
            catch
            {
                _host.CloseSqlAccount();
                _clock.Sleep(TimeSpan.FromSeconds(5));
                _app = null;
            }
        }

        _app = _host.CreateApp();
        if (autoLogin)
        {
            var loginInfo = _host.LoadCredentials();
            if (loginInfo.Count == 0)
                throw new Exception(MissingCredentialsMessage);
            _host.Login(_app, loginInfo[0], loginInfo[1]);
        }
        return _app!;
    }

    /// <summary>
    /// Recovery on: releases the app within DisposeLimit, then gives its process (when this API started it) up to
    /// DisposeLimit to become endable and ends it; otherwise it stays recorded for the next start. Never throws.
    /// </summary>
    public void Dispose()
    {
        if (!_enabled)
        {
            _host.Release(_app);
            return;
        }
        try
        {
            object? app;
            SqlAccountProcessInfo? owned;
            lock (_sync)
            {
                app = _app;
                _app = null;
                owned = _appProcess;
            }
            var release = app == null ? Task.CompletedTask : Task.Run(() => { try { _host.Release(app); } catch { } });
            WaitUntil(_clock.UtcNow + DisposeLimit, () => release.IsCompleted, release);
            if (owned == null) return;
            WaitUntil(_clock.UtcNow + DisposeLimit, () => CheckEndable(owned) is null or "not_found", release);
            var why = CheckEndable(owned);
            if (why == "not_found" || (why == null && TryEndOwned(owned, "DISPOSE"))) ForgetIfRecorded(owned);
            else KeepAsLeftover(owned);
        }
        catch { }
    }

    public void Release()
    {
        _host.Release(_app);
        _app = null;
    }
}

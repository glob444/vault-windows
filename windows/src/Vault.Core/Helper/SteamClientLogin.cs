using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core;

// Port of Sources/VaultCore/SteamClientLogin.swift.
// - RefreshToken: CustomStringConvertible/CustomDebugStringConvertible become ToString() and [DebuggerDisplay], and
//   CustomReflectable (an empty Mirror) a [DebuggerTypeProxy] with no members, as for CredentialBytes. The bytes live in
//   a pinned array. Swift's deinit erases them when the last reference goes; here the finalizer erases them, and
//   Dispose() (Zeroize) does so at once. Its initializer is fileprivate in Swift and internal here.
// - `withBytes` passes a ReadOnlySpan that is valid only inside the body, instead of a Data value.
// - `signIn` becomes SignInAsync with a CancellationToken. Cancelling it ends with Failure.Cancelled, as Swift's
//   cancellation handler does (not with OperationCanceledException).
// - @MainActor: SignInAsync captures the caller's ActorContext (a private serial queue when there is none) and runs
//   the attempt, the helper's callbacks, the deadline and the cancellation on it.
// - `expiresAt`: Swift's Date holds any number of seconds; DateTimeOffset spans the years 1 to 9999, so a claim
//   beyond that range is clamped to the nearest representable date instead of failing.
// - The internal constructor's relay factory is an addition for tests (see NodeHelperProcess).

/// <summary>Owns one grant token in memory. It cannot be serialized or revealed by reflection.</summary>
[DebuggerDisplay("RefreshToken(redacted)")]
[DebuggerTypeProxy(typeof(RedactedDebugView))]
public sealed class RefreshToken : IDisposable
{
    private readonly Lock mutex = new();
    private byte[] bytes;

    public string SteamID { get; }
    public ValueList<string> Audiences { get; }
    public DateTimeOffset? ExpiresAt { get; }

    public override string ToString() => "RefreshToken(redacted)";

    internal RefreshToken(ReadOnlySpan<byte> bytes, string steamID)
    {
        if (JWT.Payload(bytes) is not { } claims || claims["sub"] is not JsonValue subject || subject.GetValueKind() != JsonValueKind.String
            || Strings(claims["aud"]) is not { } audiences || !audiences.Contains("client"))
        {
            throw SteamClientLogin.Failure.InvalidToken;
        }
        if (!string.Equals(subject.GetValue<string>(), steamID, StringComparison.Ordinal)) throw SteamClientLogin.Failure.AccountMismatch;
        this.bytes = CredentialBytes.Allocate(bytes.Length);
        bytes.CopyTo(this.bytes);
        SteamID = steamID; Audiences = audiences;
        ExpiresAt = Expiry(claims["exp"]);
    }

    /// <summary>Only internal credential consumers should use this scoped buffer access.</summary>
    public T WithBytes<T>(Func<ReadOnlySpan<byte>, T> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        lock (mutex) return body(bytes);
    }

    public void Zeroize()
    {
        lock (mutex)
        {
            CryptographicOperations.ZeroMemory(bytes);
            bytes = [];
        }
    }

    /// <summary>Swift's deinit, deterministically.</summary>
    public void Dispose()
    {
        Zeroize();
        GC.SuppressFinalize(this);
    }

    ~RefreshToken() => CryptographicOperations.ZeroMemory(bytes);

    /// <summary><c>as? [String]</c>: an array whose every element is a string.</summary>
    private static ValueList<string>? Strings(JsonNode? node)
    {
        if (node is not JsonArray array) return null;
        List<string> values = [];
        foreach (var item in array)
        {
            if (item is not JsonValue value || value.GetValueKind() != JsonValueKind.String) return null;
            values.Add(value.GetValue<string>());
        }
        return values.ToValueList();
    }

    /// <summary><c>(claims["exp"] as? NSNumber).map { Date(timeIntervalSince1970: $0.doubleValue) }</c>: numbers and booleans.</summary>
    private static DateTimeOffset? Expiry(JsonNode? node)
    {
        if (node is not JsonValue exp) return null;
        double seconds;
        switch (exp.GetValueKind())
        {
            case JsonValueKind.Number: seconds = double.Parse(exp.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture); break;
            case JsonValueKind.True: seconds = 1; break;
            case JsonValueKind.False: seconds = 0; break;
            default: return null;
        }
        var ticks = seconds * TimeSpan.TicksPerSecond;
        if (ticks >= DateTimeOffset.MaxValue.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) return DateTimeOffset.MaxValue;
        if (ticks <= DateTimeOffset.MinValue.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) return DateTimeOffset.MinValue;
        return SwiftDate.FromUnixSeconds(seconds);
    }
}

/// <summary>A client login is independent of Vault's saved mobile session.</summary>
public sealed class SteamClientLogin
{
    public sealed class Failure : Exception, IEquatable<Failure>
    {
        public enum Case
        {
            Unavailable, InvalidRequest, InvalidResponse, InvalidToken, AccountMismatch,
            EmailGuard, GuardRejected, BadPassword, SignedInElsewhere, RateLimited,
            ConnectionFailed, TimedOut, Cancelled,
        }

        public Case Kind { get; }

        private Failure(Case kind) => Kind = kind;

        public static Failure Unavailable => new(Case.Unavailable);
        public static Failure InvalidRequest => new(Case.InvalidRequest);
        public static Failure InvalidResponse => new(Case.InvalidResponse);
        public static Failure InvalidToken => new(Case.InvalidToken);
        public static Failure AccountMismatch => new(Case.AccountMismatch);
        public static Failure EmailGuard => new(Case.EmailGuard);
        public static Failure GuardRejected => new(Case.GuardRejected);
        public static Failure BadPassword => new(Case.BadPassword);
        public static Failure SignedInElsewhere => new(Case.SignedInElsewhere);
        public static Failure RateLimited => new(Case.RateLimited);
        public static Failure ConnectionFailed => new(Case.ConnectionFailed);
        public static Failure TimedOut => new(Case.TimedOut);
        public static Failure Cancelled => new(Case.Cancelled);

        /// <summary>Swift's <c>errorDescription</c>.</summary>
        public override string Message => Kind switch
        {
            Case.Unavailable => "The Steam login helper is unavailable.",
            Case.InvalidRequest => "The account's login details are incomplete or invalid.",
            Case.InvalidResponse or Case.InvalidToken => "Steam returned an invalid client session.",
            Case.AccountMismatch => "Steam signed in a different account. No session was accepted.",
            Case.EmailGuard => "This account requires email Steam Guard.",
            Case.GuardRejected => "Steam rejected the Guard code.",
            Case.BadPassword => "Steam rejected the password.",
            Case.SignedInElsewhere => "This account signed in elsewhere.",
            Case.RateLimited => "Steam is limiting sign-in attempts. Try again later.",
            Case.ConnectionFailed => "The Steam sign-in connection failed.",
            Case.TimedOut => "Steam did not finish signing in in time.",
            _ => "Steam sign-in was cancelled.",
        };

        /// <summary>Swift's <c>init(code:)</c>: unknown codes, and whatever detail they carry, become connectionFailed.</summary>
        internal static Failure FromCode(string code) => code switch
        {
            "INVALID_REQUEST" => InvalidRequest,
            "ACCOUNT_MISMATCH" => AccountMismatch,
            "EMAIL_GUARD" => EmailGuard,
            "GUARD_REJECTED" => GuardRejected,
            "BAD_PASSWORD" => BadPassword,
            "SIGNED_IN_ELSEWHERE" => SignedInElsewhere,
            "RATE_LIMITED" => RateLimited,
            "TIMEOUT" => TimedOut,
            "CANCELLED" => Cancelled,
            _ => ConnectionFailed,
        };

        public bool Equals(Failure? other) => other is not null && other.Kind == Kind;
        public override bool Equals(object? obj) => Equals(obj as Failure);
        public override int GetHashCode() => Kind.GetHashCode();
        public static bool operator ==(Failure? left, Failure? right) => left is null ? right is null : left.Equals(right);
        public static bool operator !=(Failure? left, Failure? right) => !(left == right);
    }

    private readonly string runtime;
    private readonly string script;
    private readonly string steamID;
    private readonly ProxyEndpoint? proxyEndpoint;
    private readonly double timeout;
    private readonly Action<IReadOnlyList<string>?>? destinationAudit;
    private readonly BrowserRelayFactory? relays;

    public SteamClientLogin(string runtime, string script, string steamID, ProxyEndpoint? proxyEndpoint = null, double timeout = 95,
        Action<IReadOnlyList<string>?>? destinationAudit = null)
        : this(runtime, script, steamID, proxyEndpoint, timeout, destinationAudit, relays: null) { }

    internal SteamClientLogin(string runtime, string script, string steamID, ProxyEndpoint? proxyEndpoint, double timeout,
        Action<IReadOnlyList<string>?>? destinationAudit, BrowserRelayFactory? relays)
    {
        this.runtime = runtime; this.script = script; this.steamID = steamID;
        this.proxyEndpoint = proxyEndpoint; this.timeout = timeout; this.destinationAudit = destinationAudit;
        this.relays = relays;
    }

    public async Task<RefreshToken> SignInAsync(string login, string password, string code, CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(timeout) || !(timeout > 0) || timeout > 100) throw Failure.InvalidRequest;
        var actor = ActorContext.Capture();
        var attempt = new Attempt(steamID, destinationAudit);
        // withTaskCancellationHandler's onCancel: Task { @MainActor in attempt.finish(.failure(.cancelled)) }.
        using var registration = cancellationToken.Register(() => actor.Post(() => attempt.Finish(Failure.Cancelled)));
        // The body of withCheckedThrowingContinuation, on the actor, so that the helper captures the same context.
        await actor.InvokeAsync(() =>
        {
            if (attempt.IsFinished) return;
            if (cancellationToken.IsCancellationRequested) { attempt.Finish(Failure.Cancelled); return; }
            try
            {
                attempt.Helper = new NodeHelperProcess(runtime, script, attempt.Receive, () => attempt.Finish(Failure.ConnectionFailed),
                    proxyEndpoint, timeout: 100, auditDestinations: destinationAudit is not null, relays);
                attempt.StartTimer(timeout, actor);
                attempt.Helper.Send(new JsonObject
                {
                    ["operation"] = "login", ["login"] = login, ["password"] = password, ["code"] = code, ["steamID"] = steamID,
                });
            }
            catch (NodeHelperProcess.Failure error) when (error.Kind == NodeHelperProcess.Failure.Case.InvalidRequest)
            {
                attempt.Finish(Failure.InvalidRequest);
            }
            catch (Exception error) when (error is NodeHelperProcess.Failure or ProxyError)
            {
                attempt.Finish(Failure.Unavailable);
            }
        }).ConfigureAwait(true);
        return await attempt.Completion.ConfigureAwait(true);
    }

    /// <summary>One sign-in. Every member runs on the actor of <see cref="SignInAsync"/>.</summary>
    private sealed class Attempt(string steamID, Action<IReadOnlyList<string>?>? destinationAudit)
    {
        private readonly TaskCompletionSource<RefreshToken> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource? timer;

        public NodeHelperProcess? Helper { get; set; }

        /// <summary>Swift's <c>continuation == nil</c> after <c>finish</c>.</summary>
        public bool IsFinished { get; private set; }

        public Task<RefreshToken> Completion => completion.Task;

        public void StartTimer(double timeout, ActorContext actor)
        {
            var source = new CancellationTokenSource();
            timer = source;
            _ = Run(source.Token);

            async Task Run(CancellationToken cancellationToken)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(timeout), cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (cancellationToken.IsCancellationRequested) return;
                actor.Post(() => Finish(Failure.TimedOut));
            }
        }

        public void Finish(Failure failure) => Finish(null, failure);

        private void Finish(RefreshToken? token, Failure? failure)
        {
            if (IsFinished)
            {
                // Swift drops the token here, and its deinit erases it.
                token?.Dispose();
                return;
            }
            IsFinished = true;
            timer?.Cancel(); timer = null;
            destinationAudit?.Invoke(Helper?.DestinationAudit);
            // cancel(), then the last reference goes (deinit).
            Helper?.Cancel(); Helper?.Dispose(); Helper = null;
            if (token is not null) completion.SetResult(token);
            else completion.SetException(failure!);
        }

        public void Receive(ReadOnlySpan<byte> data)
        {
            Dictionary<string, byte[]>? fields = null;
            try
            {
                fields = Fields(data);
                var kind = fields.GetValueOrDefault("event");
                if (kind is not null && kind.AsSpan().SequenceEqual("result"u8))
                {
                    if (fields.Count != 2 || !fields.TryGetValue("refreshToken", out var bytes)) throw Failure.InvalidResponse;
                    Finish(new RefreshToken(bytes, steamID), null);
                }
                else if (kind is not null && kind.AsSpan().SequenceEqual("error"u8))
                {
                    if (fields.Count != 2 || !fields.TryGetValue("code", out var code)) throw Failure.InvalidResponse;
                    Finish(Failure.FromCode(Encoding.UTF8.GetString(code)));
                }
                else throw Failure.InvalidResponse;
            }
            catch (Failure failure) { Finish(failure); }
            finally
            {
                if (fields is not null) foreach (var value in fields.Values) CryptographicOperations.ZeroMemory(value);
            }
        }

        /// <summary>
        /// The helper emits a flat ASCII object. Parse its token as bytes, reject
        /// duplicate keys/escapes/extra fields, and never form a token String.
        /// </summary>
        private static Dictionary<string, byte[]> Fields(ReadOnlySpan<byte> data)
        {
            if (data.Length > 32768) throw Failure.InvalidResponse;
            var index = 0;
            var values = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            try
            {
                Consume(data, ref index, (byte)'{');
                while (true)
                {
                    var (keyStart, keyLength) = ReadString(data, ref index);
                    var keyBytes = data.Slice(keyStart, keyLength);
                    string key;
                    if (keyBytes.SequenceEqual("event"u8)) key = "event";
                    else if (keyBytes.SequenceEqual("refreshToken"u8)) key = "refreshToken";
                    else if (keyBytes.SequenceEqual("code"u8)) key = "code";
                    else throw Failure.InvalidResponse;
                    if (values.ContainsKey(key)) throw Failure.InvalidResponse;
                    Consume(data, ref index, (byte)':');
                    var (valueStart, valueLength) = ReadString(data, ref index);
                    var value = CredentialBytes.Allocate(valueLength);
                    data.Slice(valueStart, valueLength).CopyTo(value);
                    values[key] = value;
                    Whitespace(data, ref index);
                    if (index < data.Length && data[index] == (byte)',') { index++; continue; }
                    Consume(data, ref index, (byte)'}');
                    Whitespace(data, ref index);
                    if (index != data.Length) throw Failure.InvalidResponse;
                    return values;
                }
            }
            catch (Failure)
            {
                foreach (var value in values.Values) CryptographicOperations.ZeroMemory(value);
                throw Failure.InvalidResponse;
            }
        }

        private static void Whitespace(ReadOnlySpan<byte> data, ref int index)
        {
            while (index < data.Length && data[index] is 9 or 10 or 13 or 32) index++;
        }

        private static void Consume(ReadOnlySpan<byte> data, ref int index, byte value)
        {
            Whitespace(data, ref index);
            if (index >= data.Length || data[index] != value) throw Failure.InvalidResponse;
            index++;
        }

        /// <summary>A string of printable ASCII without escapes; returns where its contents are.</summary>
        private static (int Start, int Length) ReadString(ReadOnlySpan<byte> data, ref int index)
        {
            Consume(data, ref index, (byte)'"');
            var start = index;
            while (index < data.Length && data[index] != (byte)'"')
            {
                if (data[index] < 32 || data[index] > 126 || data[index] == (byte)'\\') throw Failure.InvalidResponse;
                index++;
            }
            if (index >= data.Length) throw Failure.InvalidResponse;
            var result = (start, index - start);
            index++;
            return result;
        }
    }
}

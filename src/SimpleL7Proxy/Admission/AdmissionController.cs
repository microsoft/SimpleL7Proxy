using System.Buffers;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using SharedParser.Tokenomics.LLM.Usage;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Proxy;
using SimpleL7Proxy.Tokenomics;

namespace SimpleL7Proxy.Admission;

/// <summary>Request facts used for one admission decision. Contains no prompt content.</summary>
internal sealed record AdmissionInput(
    string ReservationId,
    string? CallerAppId,
    string Model,
    string Operation,
    long BodyBytes,
    long? OutputBound,
    bool OutputBoundInvalid,
    string? UserAttribute,
    int? FailureStatus = null,
    string? FailureReason = null,
    bool FailureRefusesInAllModes = false,
    long? Choices = null,
    bool Ambiguous = false);

/// <summary>Outcome of one admission decision.</summary>
public sealed record AdmissionResult(
    string Decision,
    string Reason,
    int StatusCode,
    string? PolicyVersion,
    AdmissionTicket? Ticket,
    AdmissionReserveResult? Limit = null,
    AdmissionAmount? Estimate = null)
{
    public bool Refused => Decision == AdmissionController.DecisionDeny;
}

/// <summary>Outcome of the admission check that runs before each backend dispatch.</summary>
internal sealed record AdmissionDispatchDecision(string? Reason, bool Refuse, AdmissionReserveResult? Limit = null)
{
    public static readonly AdmissionDispatchDecision Allowed = new(null, false);
}

/// <summary>
/// Post-authentication, pre-queue admission for token limits and dollar budgets.
/// </summary>
/// <remarks>
/// The proxy calls <see cref="AdmitAsync"/> after bearer validation and before queue insertion,
/// <see cref="BeforeDispatchAsync"/> before every backend send, <see cref="EndAttempt"/> after
/// every backend attempt, <see cref="SettleFromResponseAsync"/> after the response is streamed,
/// and <see cref="CompleteAsync"/> when the request leaves the worker. When the mode is Off,
/// every method returns immediately and proxy behavior is unchanged.
/// </remarks>
public sealed partial class AdmissionController : IConfigChangeSubscriber
{
    public const string DecisionAllow = "allow";
    public const string DecisionDeny = "deny";
    public const string DecisionWouldDeny = "would-deny";
    public const string DecisionHeader = "S7P-Admission-Decision";
    public const string ReasonHeader = "S7P-Admission-Reason";
    public const string PolicyVersionHeader = "S7P-Admission-Policy-Version";
    public const string WindowHeader = "S7P-Admission-Window";
    public const string ResetHeader = "S7P-Admission-Reset";
    public const int DefaultMaxBodyBytes = 16 * 1024 * 1024;
    public const int DefaultBodyReadTimeoutMs = 5000;
    internal const long MaxOutputBound = 1_000_000_000;
    internal const long MaxChoices = 128;
    internal const int MaxUserAttributeLength = 256;

    private readonly IAdmissionLedger _ledger;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly object _policyGate = new();
    private readonly bool _modeValid;
    private readonly bool _allowEphemeralLedger;
    private readonly int _maxBodyBytes;
    private readonly TimeSpan _bodyReadTimeout;
    private readonly int _maxConcurrentBodyReads;
    private readonly ConditionalWeakTable<HttpListenerContext, BufferedBody> _bufferedBodies = new();
    private int _bodyReadsInFlight;
    private volatile AdmissionPolicy? _policy;

    public AdmissionController(
        IOptions<ProxyConfig> options,
        IAdmissionLedger ledger,
        ConfigChangeNotifier configChangeNotifier,
        ILogger<AdmissionController> logger)
        : this(options.Value, ledger, logger, TimeProvider.System)
    {
        ArgumentNullException.ThrowIfNull(configChangeNotifier);
        configChangeNotifier.Subscribe(this, [o => o.AdmissionPolicy]);
    }

    internal AdmissionController(ProxyConfig options, IAdmissionLedger ledger, ILogger logger, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? throw new ArgumentNullException(nameof(time));

        _modeValid = TryParseMode(options.AdmissionMode, out var mode);
        Mode = _modeValid ? mode : AdmissionMode.Enforce;
        _allowEphemeralLedger = options.AdmissionAllowEphemeralLedger;
        _maxBodyBytes = options.AdmissionMaxBodyBytes > 0 ? options.AdmissionMaxBodyBytes : DefaultMaxBodyBytes;
        _bodyReadTimeout = TimeSpan.FromMilliseconds(
            options.AdmissionBodyReadTimeoutMs > 0 ? options.AdmissionBodyReadTimeoutMs : DefaultBodyReadTimeoutMs);
        _maxConcurrentBodyReads = Math.Max(1, options.MaxQueueLength);

        if (!Enabled)
        {
            return;
        }

        if (!_modeValid)
        {
            _logger.LogError("Admission:Mode value is not off, observe or enforce; every request is refused with admission_mode_invalid.");
        }

        if (!_ledger.IsDurable)
        {
            _logger.LogWarning(
                "Admission ledger '{Ledger}' is not durable: usage is per replica and resets on restart. {Behavior}",
                _ledger.Name,
                _allowEphemeralLedger || Mode == AdmissionMode.Observe
                    ? "Admission:AllowEphemeralLedger permits it."
                    : "Enforce mode refuses requests with ledger_not_durable.");
        }

        if (string.IsNullOrWhiteSpace(options.AdmissionPolicy))
        {
            _logger.LogWarning("Admission is {Mode} but Admission:Policy is empty; requests are refused with policy_unavailable.", Mode);
        }
        else
        {
            TryActivatePolicy(options.AdmissionPolicy, out _);
        }
    }

    public AdmissionMode Mode { get; }

    public bool Enabled => Mode != AdmissionMode.Off;

    public AdmissionPolicy? ActivePolicy => _policy;

    public string? LastPolicyError { get; private set; }

    public IAdmissionLedger Ledger => _ledger;

    /// <summary>Destination for admission events. Tests replace it to capture events.</summary>
    internal Action<ProxyEvent> EventSink { get; set; } = static e => e.SendEvent();

    /// <summary>Parses Admission:Mode. Empty means Off; any value other than off, observe or enforce is invalid.</summary>
    public static bool TryParseMode(string? value, out AdmissionMode mode)
    {
        mode = AdmissionMode.Off;
        var normalized = value?.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case null or "" or "off":
                return true;
            case "observe":
                mode = AdmissionMode.Observe;
                return true;
            case "enforce":
                mode = AdmissionMode.Enforce;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Validates and activates a policy document. Invalid documents never activate and the last
    /// valid version stays active. A version string can only ever identify one document.
    /// </summary>
    public bool TryActivatePolicy(string? json, out string error)
    {
        if (!AdmissionPolicy.TryParse(json, out var candidate, out error))
        {
            LastPolicyError = error;
            _logger.LogError(
                "Admission policy rejected ({Error}); active version remains {Version}.",
                error,
                _policy?.Version ?? "(none)");
            return false;
        }

        lock (_policyGate)
        {
            var current = _policy;
            if (current is not null && current.Version == candidate!.Version)
            {
                if (current.ContentHash == candidate.ContentHash)
                {
                    return true;
                }

                error = $"policy version '{candidate.Version}' was republished with different content; publish a new version";
                LastPolicyError = error;
                _logger.LogError("Admission policy rejected ({Error}).", error);
                return false;
            }

            _policy = candidate;
            LastPolicyError = null;
        }

        _logger.LogInformation("Admission policy version {Version} activated.", candidate!.Version);
        return true;
    }

    public Task OnConfigChangedAsync(IReadOnlyList<ConfigChange> changes, ProxyConfig backendOptions, CancellationToken cancellationToken)
    {
        if (Enabled && !string.IsNullOrWhiteSpace(backendOptions.AdmissionPolicy))
        {
            TryActivatePolicy(backendOptions.AdmissionPolicy, out _);
        }

        return Task.CompletedTask;
    }

    public void InitVars()
    {
    }

    /// <summary>
    /// Admits a request after authentication and before queue insertion. Throws a
    /// <see cref="ProxyErrorException"/> with the refusal status when the request is refused.
    /// </summary>
    public async Task AdmitAsync(RequestData rd)
    {
        ArgumentNullException.ThrowIfNull(rd);
        if (!Enabled)
        {
            return;
        }

        var body = await ReadBodyAsync(rd).ConfigureAwait(false);
        var info = body.FailureReason is null ? ParseBody(body.Bytes.Span) : default;
        var userHeader = _policy?.UserAttributeHeader;
        var input = new AdmissionInput(
            ReservationIdFor(rd),
            rd.ValidatedCallerAppId?.ToString("D"),
            info.Model ?? string.Empty,
            RequestTransformer.ModelApiName(rd.Path ?? string.Empty).ToString(),
            body.Length,
            info.OutputBound,
            info.OutputBoundInvalid,
            userHeader is null ? null : rd.Headers?[userHeader],
            body.FailureStatus,
            body.FailureReason,
            body.RefusesInAllModes,
            info.Choices,
            info.Ambiguous);

        var result = await EvaluateAsync(input).ConfigureAwait(false);
        rd.Admission = result.Ticket;
        rd.EventData["S7P-Admission-Decision"] = result.Decision;
        rd.EventData["S7P-Admission-Reason"] = result.Reason;
        rd.EventData["S7P-Admission-Policy-Version"] = result.PolicyVersion ?? string.Empty;
        EmitDecisionEvent("S7P-Admission", input, result, rd);

        if (!result.Refused)
        {
            return;
        }

        if (rd.Context is { } context)
        {
            context.Response.Headers[DecisionHeader] = DecisionDeny;
            context.Response.Headers[ReasonHeader] = result.Reason;
            if (result.PolicyVersion is not null)
            {
                context.Response.Headers[PolicyVersionHeader] = result.PolicyVersion;
            }

            if (result.Limit is { Window: { } window, ResetAtUtc: { } reset })
            {
                context.Response.Headers[WindowHeader] = window.ToString().ToLowerInvariant();
                context.Response.Headers[ResetHeader] = AdmissionWindows.Format(reset);
            }
        }

        throw new ProxyErrorException(
            ProxyErrorException.ErrorType.Rejected,
            (HttpStatusCode)result.StatusCode,
            "Admission denied: " + result.Reason);
    }

    /// <summary>Evaluates one admission request and, when admitted, reserves its first paid slot.</summary>
    internal async Task<AdmissionResult> EvaluateAsync(AdmissionInput input)
    {
        var policy = _policy;
        var version = policy?.Version;
        if (!_modeValid)
        {
            return Refuse(503, "admission_mode_invalid", version, inAllModes: true);
        }

        // A failed read has consumed part of the body, so the request cannot be forwarded in any mode.
        if (input.FailureReason is not null && input.FailureRefusesInAllModes)
        {
            return Refuse(input.FailureStatus ?? 400, input.FailureReason, version, inAllModes: true);
        }

        if (policy is null)
        {
            return Refuse(503, "policy_unavailable", null);
        }

        var caller = AdmissionPolicy.NormalizeCaller(input.CallerAppId);
        if (caller is null)
        {
            return Refuse(403, "caller_unverified", version);
        }

        if (input.FailureReason is not null)
        {
            return Refuse(input.FailureStatus ?? 400, input.FailureReason, version, input.FailureRefusesInAllModes);
        }

        if (input.Ambiguous)
        {
            return Refuse(400, "request_ambiguous", version);
        }

        string? observed = null;
        if (!_ledger.IsDurable && !_allowEphemeralLedger)
        {
            if (Mode == AdmissionMode.Enforce)
            {
                return Refuse(503, "ledger_not_durable", version);
            }

            observed = "ledger_not_durable";
        }

        var model = AdmissionPolicy.NormalizeModel(input.Model);
        var scopes = policy.MatchScopes(caller, model, input.Operation);
        if (scopes.Count == 0)
        {
            return Refuse(403, "no_grant", version);
        }

        var inputTokens = (long)Math.Ceiling(input.BodyBytes / policy.InputBytesPerToken);
        var maxInput = MinOf(scopes.Select(s => s.MaxInputTokens));
        if (inputTokens > maxInput)
        {
            return Refuse(413, "input_exceeds_grant", version);
        }

        if (input.OutputBoundInvalid)
        {
            return Refuse(400, "output_bound_invalid", version);
        }

        var maxOutput = MinOf(scopes.Select(s => s.MaxOutputTokens));
        long outputTokens;
        if (input.OutputBound is { } requested)
        {
            outputTokens = requested;
        }
        else if (maxOutput is null && policy.DefaultMaxOutputTokens is { } assumed)
        {
            outputTokens = assumed * (input.Choices ?? 1);
        }
        else
        {
            return Refuse(400, "output_bound_required", version);
        }

        if (outputTokens > maxOutput)
        {
            return Refuse(400, "output_bound_exceeds_grant", version);
        }

        string? userSuffix = null;
        if (scopes.Any(s => s.UserLimits is not null))
        {
            var attribute = input.UserAttribute?.Trim();
            if (string.IsNullOrEmpty(attribute))
            {
                return Refuse(400, "user_attribute_required", version);
            }

            if (attribute.Length > MaxUserAttributeLength)
            {
                return Refuse(400, "user_attribute_invalid", version);
            }

            userSuffix = UserKeySuffix(caller, attribute);
        }

        var requiresPrice = scopes.Any(s => s.HasUsdLimit);
        var priced = policy.TryGetPrice(model, out var price);
        if (requiresPrice && !priced)
        {
            if (Mode == AdmissionMode.Enforce)
            {
                return Refuse(403, "price_unknown", version);
            }

            observed ??= "price_unknown";
        }

        var attempt = new AdmissionAmount(
            inputTokens + outputTokens,
            priced ? (inputTokens * Math.Max(price.Input, price.CachedInput)) + (outputTokens * price.Output) : 0m,
            priced);
        var keys = BuildKeys(caller, model, input.Operation, scopes, userSuffix);
        var ticket = new AdmissionTicket(
            input.ReservationId,
            Mode,
            policy.Version,
            caller,
            model,
            input.Operation,
            keys,
            attempt,
            policy.DownstreamAttemptsPerDispatch,
            policy.MaxPaidAttempts,
            requiresPrice)
        {
            EstimatedInputTokens = inputTokens,
            EstimatedOutputTokens = outputTokens,
            UserKeySuffix = userSuffix,
            PriceSnapshot = policy
        };

        AdmissionReserveResult? limit = null;
        if (keys.Count > 0)
        {
            var reserve = await ReserveAsync(ticket, 0).ConfigureAwait(false);
            switch (reserve.Status)
            {
                case AdmissionReserveStatus.Reserved:
                case AdmissionReserveStatus.AlreadyReserved:
                    break;

                case AdmissionReserveStatus.LimitExceeded when Mode == AdmissionMode.Enforce:
                    return Refuse(429, LimitReason(reserve), version, limit: reserve, estimate: ticket.SlotAmount);

                case AdmissionReserveStatus.LimitExceeded:
                    limit = reserve;
                    observed ??= LimitReason(reserve);
                    break;

                case AdmissionReserveStatus.Unpriced:
                    return Refuse(403, "price_unknown", version);

                default:
                    return Refuse(503, "ledger_unavailable", version);
            }
        }

        lock (ticket.Gate)
        {
            ticket.Slots.Add(AdmissionSlotState.Available);
            ticket.SlotModels.Add(model);
        }

        return new AdmissionResult(
            observed is null ? DecisionAllow : DecisionWouldDeny,
            observed ?? "granted",
            200,
            policy.Version,
            ticket,
            limit,
            ticket.SlotAmount);

        AdmissionResult Refuse(
            int status,
            string reason,
            string? policyVersion,
            bool inAllModes = false,
            AdmissionReserveResult? limit = null,
            AdmissionAmount? estimate = null) =>
            Mode == AdmissionMode.Enforce || inAllModes
                ? new AdmissionResult(DecisionDeny, reason, status, policyVersion, null, limit, estimate)
                : new AdmissionResult(DecisionWouldDeny, reason, 200, policyVersion, null, limit, estimate);
    }

    /// <summary>
    /// Runs immediately before a backend send. Re-checks the grant, approves model substitution
    /// only within the reservation, and opens a new paid slot when the previous one is spent.
    /// </summary>
    public async Task BeforeDispatchAsync(RequestData rd)
    {
        ArgumentNullException.ThrowIfNull(rd);
        if (!Enabled)
        {
            return;
        }

        var decision = await PrepareDispatchAsync(rd.Admission, rd.EffectiveModel, rd.IsBackgroundCheck).ConfigureAwait(false);
        if (decision.Reason is null)
        {
            return;
        }

        var outcome = decision.Refuse ? DecisionDeny : DecisionWouldDeny;
        rd.EventData["S7P-Admission-Decision"] = outcome;
        rd.EventData["S7P-Admission-Reason"] = decision.Reason;
        EmitTicketEvent("S7P-AdmissionDispatch", rd.Admission, rd, ev =>
        {
            ev.Status = decision.Refuse ? HttpStatusCode.Forbidden : HttpStatusCode.OK;
            ev["Decision"] = outcome;
            ev["Reason"] = decision.Reason;
            AddLimit(ev, decision.Limit);
        });

        if (decision.Refuse)
        {
            throw new ProxyErrorException(
                ProxyErrorException.ErrorType.Rejected,
                HttpStatusCode.Forbidden,
                "Admission denied: " + decision.Reason);
        }
    }

    internal async Task<AdmissionDispatchDecision> PrepareDispatchAsync(AdmissionTicket? ticket, string? effectiveModel, bool isBackgroundCheck)
    {
        if (!Enabled)
        {
            return AdmissionDispatchDecision.Allowed;
        }

        var enforce = Mode == AdmissionMode.Enforce;
        if (!_modeValid)
        {
            return new AdmissionDispatchDecision("admission_mode_invalid", true);
        }

        if (ticket is null)
        {
            return isBackgroundCheck
                ? AdmissionDispatchDecision.Allowed
                : new AdmissionDispatchDecision("admission_state_missing", enforce);
        }

        var policy = _policy;
        if (policy is null)
        {
            return new AdmissionDispatchDecision("policy_unavailable", enforce);
        }

        var effective = AdmissionPolicy.NormalizeModel(effectiveModel);
        var dispatchModel = effective.Length == 0 || effective == "unknown" ? ticket.Model : effective;
        var scopes = policy.MatchScopes(ticket.CallerAppId, dispatchModel, ticket.Operation);
        if (scopes.Count == 0)
        {
            return new AdmissionDispatchDecision(
                dispatchModel == ticket.Model ? "grant_revoked" : "model_substitution_exceeds_reservation",
                enforce);
        }

        if (dispatchModel != ticket.Model)
        {
            var reason = CheckSubstitution(ticket, dispatchModel, scopes);
            if (reason is not null)
            {
                return new AdmissionDispatchDecision(reason, enforce);
            }
        }

        int slot;
        lock (ticket.Gate)
        {
            for (var i = 0; i < ticket.Slots.Count; i++)
            {
                if (ticket.Slots[i] == AdmissionSlotState.Dispatched)
                {
                    ticket.Slots[i] = AdmissionSlotState.Retained;
                }
            }

            var available = ticket.Slots.IndexOf(AdmissionSlotState.Available);
            if (available >= 0)
            {
                ticket.Slots[available] = AdmissionSlotState.Dispatched;
                ticket.SlotModels[available] = dispatchModel;
                ticket.DispatchModel = dispatchModel;
                return AdmissionDispatchDecision.Allowed;
            }

            if (ticket.Slots.Count >= ticket.MaxPaidAttempts)
            {
                return new AdmissionDispatchDecision("paid_attempts_exhausted", enforce);
            }

            slot = ticket.Slots.Count;
        }

        AdmissionReserveResult? limit = null;
        string? observed = null;
        if (ticket.Keys.Count > 0)
        {
            var reserve = await ReserveAsync(ticket, slot).ConfigureAwait(false);
            switch (reserve.Status)
            {
                case AdmissionReserveStatus.Reserved:
                case AdmissionReserveStatus.AlreadyReserved:
                    break;

                case AdmissionReserveStatus.LimitExceeded when enforce:
                    return new AdmissionDispatchDecision(LimitReason(reserve), true, reserve);

                case AdmissionReserveStatus.LimitExceeded:
                    limit = reserve;
                    observed = LimitReason(reserve);
                    break;

                case AdmissionReserveStatus.Unpriced:
                    return new AdmissionDispatchDecision("price_unknown", enforce);

                default:
                    return new AdmissionDispatchDecision("ledger_unavailable", enforce);
            }
        }

        lock (ticket.Gate)
        {
            ticket.Slots.Add(AdmissionSlotState.Dispatched);
            ticket.SlotModels.Add(dispatchModel);
            ticket.DispatchModel = dispatchModel;
        }

        return observed is null ? AdmissionDispatchDecision.Allowed : new AdmissionDispatchDecision(observed, false, limit);
    }

    /// <summary>
    /// Records the outcome of one backend attempt. <paramref name="statusCode"/> is null when no
    /// response was received (timeout, transport failure, eviction), which keeps the slot charged.
    /// </summary>
    public void EndAttempt(RequestData rd, int? statusCode, bool succeeded)
    {
        if (Enabled)
        {
            EndAttempt(rd?.Admission, statusCode, succeeded);
        }
    }

    internal static void EndAttempt(AdmissionTicket? ticket, int? statusCode, bool succeeded)
    {
        if (ticket is null)
        {
            return;
        }

        lock (ticket.Gate)
        {
            var slot = ticket.Slots.IndexOf(AdmissionSlotState.Dispatched);
            if (slot < 0)
            {
                return;
            }

            ticket.Slots[slot] = succeeded
                ? AdmissionSlotState.InFlight
                : statusCode is { } status && IsDeclinedStatus(status)
                    ? DeclinedState(ticket)
                    : AdmissionSlotState.Retained;
        }
    }

    /// <summary>
    /// Settles the in-flight slot from usage reported in the response. Without reported usage the
    /// slot stays charged unless the backend declined the work.
    /// </summary>
    public Task SettleFromResponseAsync(RequestData rd, int statusCode) =>
        Enabled && rd?.Admission is { } ticket
            ? SettleFromUsageAsync(ticket, LLMHandler.PopulateUsage(ticket.DispatchModel, rd.EventData), statusCode)
            : Task.CompletedTask;

    internal async Task SettleFromUsageAsync(AdmissionTicket ticket, LLMStats usage, int statusCode)
    {
        int slot;
        string slotModel;
        lock (ticket.Gate)
        {
            slot = ticket.Slots.IndexOf(AdmissionSlotState.InFlight);
            if (slot < 0)
            {
                return;
            }

            if (!usage.UsageAvailable)
            {
                if (IsDeclinedStatus(statusCode))
                {
                    ticket.Slots[slot] = DeclinedState(ticket);
                }

                return;
            }

            slotModel = ticket.SlotModels[slot];
        }

        var actual = ActualAmount(ticket, slotModel, usage);
        if (actual is null)
        {
            return;
        }

        if (ticket.Keys.Count == 0 || await SettleSafeAsync(ticket, slot, AdmissionSettlementKind.Actual, actual).ConfigureAwait(false))
        {
            lock (ticket.Gate)
            {
                ticket.Slots[slot] = AdmissionSlotState.Settled;
            }
        }
    }

    /// <summary>
    /// Closes every open slot when the request leaves the proxy. Never-dispatched slots are
    /// released; slots whose outcome is unknown stay charged. Safe to call more than once.
    /// </summary>
    public Task CompleteAsync(RequestData rd) =>
        Enabled && rd?.Admission is { } ticket ? CompleteAsync(ticket, rd) : Task.CompletedTask;

    internal async Task CompleteAsync(AdmissionTicket ticket, RequestData? rd = null)
    {
        AdmissionSlotState[] slots;
        lock (ticket.Gate)
        {
            if (ticket.Completed)
            {
                return;
            }

            ticket.Completed = true;
            slots = [.. ticket.Slots];
        }

        int released = 0, retained = 0, declined = 0, settled = 0, errors = 0;
        for (var slot = 0; slot < slots.Length; slot++)
        {
            AdmissionSlotState final;
            bool ok = true;
            switch (slots[slot])
            {
                case AdmissionSlotState.Available:
                    final = AdmissionSlotState.Released;
                    ok = await SettleSafeAsync(ticket, slot, AdmissionSettlementKind.Released).ConfigureAwait(false);
                    released++;
                    break;

                case AdmissionSlotState.Declined:
                    final = AdmissionSlotState.Settled;
                    ok = await SettleSafeAsync(
                        ticket,
                        slot,
                        AdmissionSettlementKind.Actual,
                        ticket.AttemptAmount.Times(ticket.DownstreamAttempts - 1)).ConfigureAwait(false);
                    declined++;
                    break;

                case AdmissionSlotState.Dispatched:
                case AdmissionSlotState.InFlight:
                case AdmissionSlotState.Retained:
                    final = AdmissionSlotState.Retained;
                    ok = await SettleSafeAsync(ticket, slot, AdmissionSettlementKind.Retained).ConfigureAwait(false);
                    retained++;
                    break;

                default:
                    settled++;
                    continue;
            }

            if (!ok && ticket.Keys.Count > 0)
            {
                errors++;
            }

            lock (ticket.Gate)
            {
                ticket.Slots[slot] = final;
            }
        }

        EmitTicketEvent("S7P-AdmissionSettlement", ticket, rd, ev =>
        {
            ev["Slots"] = slots.Length.ToString();
            ev["SlotsReleased"] = released.ToString();
            ev["SlotsRetained"] = retained.ToString();
            ev["SlotsDeclined"] = declined.ToString();
            ev["SlotsSettled"] = settled.ToString();
            ev["SettlementErrors"] = errors.ToString();
        });
    }

    internal static AdmissionBodyInfo ParseBody(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
        {
            return default;
        }

        string? model = null;
        long? maxOutput = null;
        long? choices = null;
        var invalid = false;
        var ambiguous = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var reader = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = 256 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return default;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                reader.Read();
                // Backends differ on which duplicate wins, so any duplicate of a property admission reads is refused.
                if (name is "model" or "max_tokens" or "max_completion_tokens" or "max_output_tokens" or "n" or "generationConfig" &&
                    !seen.Add(name))
                {
                    ambiguous = true;
                }

                switch (name)
                {
                    case "model":
                        if (reader.TokenType == JsonTokenType.String)
                        {
                            model = reader.GetString();
                        }
                        else
                        {
                            reader.Skip();
                        }

                        break;

                    case "max_tokens":
                    case "max_completion_tokens":
                    case "max_output_tokens":
                        ReadBound(ref reader, ref maxOutput, ref invalid, minimum: 1, maximum: MaxOutputBound);
                        break;

                    case "n":
                        ReadBound(ref reader, ref choices, ref invalid, minimum: 1, maximum: MaxChoices);
                        break;

                    case "generationConfig" when reader.TokenType == JsonTokenType.StartObject:
                        var nestedSeen = new HashSet<string>(StringComparer.Ordinal);
                        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                        {
                            var nested = reader.GetString();
                            reader.Read();
                            if (nested is "maxOutputTokens" or "candidateCount" && !nestedSeen.Add(nested))
                            {
                                ambiguous = true;
                            }

                            if (nested == "maxOutputTokens")
                            {
                                ReadBound(ref reader, ref maxOutput, ref invalid, minimum: 1, maximum: MaxOutputBound);
                            }
                            else if (nested == "candidateCount")
                            {
                                ReadBound(ref reader, ref choices, ref invalid, minimum: 1, maximum: MaxChoices);
                            }
                            else
                            {
                                reader.Skip();
                            }
                        }

                        break;

                    default:
                        reader.Skip();
                        break;
                }
            }
        }
        catch (JsonException)
        {
            return new AdmissionBodyInfo(null, null, false);
        }

        long? bound = maxOutput is { } output ? output * (choices ?? 1) : null;
        return new AdmissionBodyInfo(model, bound, invalid, choices, ambiguous);

        static void ReadBound(ref Utf8JsonReader reader, ref long? target, ref bool invalid, long minimum, long maximum)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return;
            }

            if (reader.TokenType == JsonTokenType.Number &&
                reader.TryGetInt64(out var value) &&
                value >= minimum &&
                value <= maximum)
            {
                target = Math.Max(target ?? 0, value);
                return;
            }

            invalid = true;
            reader.Skip();
        }
    }

    internal static bool IsDeclinedStatus(int statusCode) =>
        statusCode is >= 300 and < 500 and not 408 and not 499;

    private static AdmissionSlotState DeclinedState(AdmissionTicket ticket) =>
        ticket.DownstreamAttempts == 1 ? AdmissionSlotState.Available : AdmissionSlotState.Declined;

    private static AdmissionAmount? ActualAmount(AdmissionTicket ticket, string slotModel, LLMStats usage)
    {
        long input = Math.Max(0, usage.InputTokens);
        long output = Math.Max(0, usage.OutputTokens);
        long cached = Math.Min(Math.Max(0, usage.CachedTokens), input);
        long tokens = Math.Max(usage.TotalTokens, input + output);
        AdmissionPrice? price = null;
        var priced = ticket.PriceSnapshot is { } snapshot && snapshot.TryGetPrice(slotModel, out price);
        if (ticket.RequiresPrice && !priced)
        {
            return null;
        }

        var usd = priced && price is not null
            ? ((input - cached) * price.Input) + (cached * price.CachedInput) + (output * price.Output)
            : 0m;
        var reported = new AdmissionAmount(tokens, usd, priced);
        return reported + ticket.AttemptAmount.Times(ticket.DownstreamAttempts - 1);
    }

    private static string? CheckSubstitution(AdmissionTicket ticket, string dispatchModel, List<AdmissionScope> scopes)
    {
        if (scopes.Any(s => s.UserLimits is not null) && ticket.UserKeySuffix is null)
        {
            return "model_substitution_exceeds_reservation";
        }

        var keys = BuildKeys(ticket.CallerAppId, dispatchModel, ticket.Operation, scopes, ticket.UserKeySuffix);
        if (!keys.Select(k => k.Key).SequenceEqual(ticket.Keys.Select(k => k.Key), StringComparer.Ordinal))
        {
            return "model_substitution_exceeds_reservation";
        }

        if (ticket.RequiresPrice || scopes.Any(s => s.HasUsdLimit))
        {
            // Quote the substitute with the same prices it will be settled at.
            if (ticket.PriceSnapshot is not { } snapshot || !snapshot.TryGetPrice(dispatchModel, out var price))
            {
                return "price_unknown";
            }

            var usd = (ticket.EstimatedInputTokens * Math.Max(price.Input, price.CachedInput)) +
                (ticket.EstimatedOutputTokens * price.Output);
            if (!ticket.AttemptAmount.Priced || usd > ticket.AttemptAmount.Usd)
            {
                return "model_substitution_exceeds_reservation";
            }
        }

        return null;
    }

    private static List<AdmissionLedgerKey> BuildKeys(
        string caller,
        string model,
        string operation,
        IEnumerable<AdmissionScope> scopes,
        string? userSuffix)
    {
        var merged = new SortedDictionary<string, AdmissionLimits>(StringComparer.Ordinal);
        foreach (var scope in scopes)
        {
            var key = $"app:{caller}|model:{(scope.Model == AdmissionPolicy.Wildcard ? AdmissionPolicy.Wildcard : model)}" +
                $"|op:{(scope.Operation == AdmissionPolicy.Wildcard ? AdmissionPolicy.Wildcard : operation)}";
            if (scope.Limits is { } limits)
            {
                Merge(key, limits);
            }

            if (scope.UserLimits is { } userLimits && userSuffix is not null)
            {
                Merge(key + "|user:" + userSuffix, userLimits);
            }
        }

        return merged.Select(entry => new AdmissionLedgerKey(entry.Key, entry.Value)).ToList();

        void Merge(string key, AdmissionLimits limits) =>
            merged[key] = merged.TryGetValue(key, out var existing) ? AdmissionLimits.Stricter(existing, limits) : limits;
    }

    private static string UserKeySuffix(string caller, string attribute) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(caller + "\n" + attribute)))[..32].ToLowerInvariant();

    private static long? MinOf(IEnumerable<long?> values)
    {
        long? result = null;
        foreach (var value in values)
        {
            if (value is { } v && (result is null || v < result))
            {
                result = v;
            }
        }

        return result;
    }

    private static string LimitReason(AdmissionReserveResult result) =>
        result.UsdLimit ? "budget_exceeded" : "token_limit_exceeded";

    private async Task<AdmissionReserveResult> ReserveAsync(AdmissionTicket ticket, int slot)
    {
        try
        {
            return await _ledger.TryReserveAsync(new AdmissionReservationRequest(
                ticket.ReservationId,
                slot,
                ticket.Keys,
                ticket.SlotAmount,
                _time.GetUtcNow().UtcDateTime,
                ticket.PolicyVersion,
                EnforceLimits: Mode == AdmissionMode.Enforce)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError("Admission ledger reservation failed ({ErrorType}).", ex.GetType().Name);
            return new AdmissionReserveResult(AdmissionReserveStatus.Unavailable, Error: ex.GetType().Name);
        }
    }

    private async Task<bool> SettleSafeAsync(AdmissionTicket ticket, int slot, AdmissionSettlementKind kind, AdmissionAmount? actual = null)
    {
        if (ticket.Keys.Count == 0)
        {
            return true;
        }

        try
        {
            return await _ledger.SettleAsync(ticket.ReservationId, slot, kind, actual).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError("Admission ledger settlement failed ({ErrorType}); the reservation stays charged.", ex.GetType().Name);
            return false;
        }
    }

    private readonly record struct BodyReadResult(
        ReadOnlyMemory<byte> Bytes,
        long Length,
        int? FailureStatus = null,
        string? FailureReason = null,
        bool RefusesInAllModes = false);

    private async Task<BodyReadResult> ReadBodyAsync(RequestData rd)
    {
        if (rd.BodyBytes is { } cached)
        {
            return new BodyReadResult(cached, cached.Length);
        }

        if (rd.Context is { } context && _bufferedBodies.TryGetValue(context, out var buffered))
        {
            _bufferedBodies.Remove(context);
            if (buffered.Result.FailureReason is null)
            {
                rd.BodyBytes = buffered.Result.Bytes;
            }

            return buffered.Result;
        }

        if (rd.Body is null)
        {
            return new BodyReadResult(ReadOnlyMemory<byte>.Empty, 0);
        }

        var declared = rd.Context?.Request.ContentLength64 ?? -1;
        if (declared > _maxBodyBytes)
        {
            // The body is left unread, so in observe mode the worker still forwards it unchanged.
            return new BodyReadResult(ReadOnlyMemory<byte>.Empty, declared, 413, "body_too_large");
        }

        var result = await ReadStreamAsync(rd.Body, declared).ConfigureAwait(false);
        if (result.FailureReason is null)
        {
            rd.BodyBytes = result.Bytes;
        }

        return result;
    }

    /// <summary>
    /// True when admission needs the request body and it can be read within <c>AdmissionMaxBodyBytes</c>.
    /// The server reads such bodies with <see cref="TryBufferBody"/> so the accept loop never waits on a client upload.
    /// </summary>
    public bool RequiresBodyBuffer(HttpListenerContext context) =>
        Enabled &&
        context.Request.HasEntityBody &&
        context.Request.ContentLength64 <= _maxBodyBytes;

    /// <summary>
    /// Reads the request body on a background task and writes the context to <paramref name="ready"/> when
    /// the read ends. Returns false without reading when the in-flight read limit is reached; admission then
    /// refuses the request with <c>admission_busy</c>, or in observe mode forwards the unread body.
    /// </summary>
    public bool TryBufferBody(HttpListenerContext context, ChannelWriter<HttpListenerContext> ready)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(ready);
        if (Interlocked.Increment(ref _bodyReadsInFlight) > _maxConcurrentBodyReads)
        {
            Interlocked.Decrement(ref _bodyReadsInFlight);
            _bufferedBodies.AddOrUpdate(
                context,
                new BufferedBody(new BodyReadResult(ReadOnlyMemory<byte>.Empty, 0, 503, "admission_busy")));
            return false;
        }

        _ = Task.Run(() => BufferBodyAsync(context, ready));
        return true;
    }

    private async Task BufferBodyAsync(HttpListenerContext context, ChannelWriter<HttpListenerContext> ready)
    {
        try
        {
            var result = await ReadStreamAsync(context.Request.InputStream, context.Request.ContentLength64).ConfigureAwait(false);
            _bufferedBodies.AddOrUpdate(context, new BufferedBody(result));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Admission could not buffer the request body ({ErrorType}).", ex.GetType().Name);
            _bufferedBodies.AddOrUpdate(
                context,
                new BufferedBody(new BodyReadResult(ReadOnlyMemory<byte>.Empty, 0, 400, "body_read_failed", RefusesInAllModes: true)));
        }
        finally
        {
            Interlocked.Decrement(ref _bodyReadsInFlight);
            if (!ready.TryWrite(context))
            {
                _bufferedBodies.Remove(context);
                context.Response.Abort();
            }
        }
    }

    private async Task<BodyReadResult> ReadStreamAsync(Stream body, long declared)
    {
        var chunk = ArrayPool<byte>.Shared.Rent(81920);
        using var timeout = new CancellationTokenSource(_bodyReadTimeout);
        try
        {
            using var buffer = new MemoryStream(declared > 0 ? (int)declared : 0);
            while (true)
            {
                var read = await body.ReadAsync(chunk.AsMemory(), timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                buffer.Write(chunk, 0, read);
                if (buffer.Length > _maxBodyBytes)
                {
                    return new BodyReadResult(ReadOnlyMemory<byte>.Empty, buffer.Length, 413, "body_too_large", RefusesInAllModes: true);
                }
            }

            var bytes = buffer.ToArray();
            return new BodyReadResult(bytes, bytes.Length);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return new BodyReadResult(ReadOnlyMemory<byte>.Empty, 0, 408, "body_read_timeout", RefusesInAllModes: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Admission could not read the request body ({ErrorType}).", ex.GetType().Name);
            return new BodyReadResult(ReadOnlyMemory<byte>.Empty, 0, 400, "body_read_failed", RefusesInAllModes: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private sealed record BufferedBody(BodyReadResult Result);

    private static string ReservationIdFor(RequestData rd) =>
        rd.Guid != Guid.Empty ? rd.Guid.ToString("D") : rd.MID;

    private void EmitDecisionEvent(string name, AdmissionInput input, AdmissionResult result, RequestData? rd)
    {
        var ev = NewEvent(name, rd, result.PolicyVersion);
        ev.Status = (HttpStatusCode)result.StatusCode;
        ev["Decision"] = result.Decision;
        ev["Reason"] = result.Reason;
        ev["PolicyVersion"] = result.PolicyVersion ?? string.Empty;
        ev["CallerAppId"] = AdmissionPolicy.NormalizeCaller(input.CallerAppId) ?? string.Empty;
        ev["Model"] = SafeLabel(AdmissionPolicy.NormalizeModel(input.Model));
        ev["Operation"] = input.Operation;
        if (result.Estimate is { } estimate)
        {
            ev["EstimatedTokens"] = estimate.Tokens.ToString();
            ev["EstimatedUsd"] = estimate.Priced ? estimate.Usd.ToString("0.########", System.Globalization.CultureInfo.InvariantCulture) : "unpriced";
        }

        AddLimit(ev, result.Limit);
        Publish(ev);
    }

    private void EmitTicketEvent(string name, AdmissionTicket? ticket, RequestData? rd, Action<ProxyEvent> addFields)
    {
        var ev = NewEvent(name, rd, ticket?.PolicyVersion);
        if (ticket is not null)
        {
            ev["PolicyVersion"] = ticket.PolicyVersion;
            ev["CallerAppId"] = ticket.CallerAppId;
            ev["Model"] = SafeLabel(ticket.Model);
            ev["DispatchModel"] = SafeLabel(ticket.DispatchModel);
            ev["Operation"] = ticket.Operation;
        }

        addFields(ev);
        Publish(ev);
    }

    private ProxyEvent NewEvent(string name, RequestData? rd, string? policyVersion)
    {
        var ev = new ProxyEvent(24)
        {
            Type = EventType.CustomEvent,
            ExportAdmission = (name, policyVersion),
            ExportCaller = rd?.EventData.ExportCaller,
            ExportAttribution = rd?.EventData.ExportAttribution ?? default,
            ExportRoute = rd?.EventData.ExportRoute,
            MID = rd?.MID ?? string.Empty,
            ParentId = rd?.ParentId is { Length: > 0 } parentId ? parentId : rd?.MID ?? string.Empty,
            Method = rd?.Method ?? "GET"
        };

        ev["Event"] = name;
        ev["Mode"] = Mode.ToString().ToLowerInvariant();
        ev["Ledger"] = _ledger.Name;
        ev["LedgerDurable"] = _ledger.IsDurable ? "true" : "false";
        if (rd?.Path is { } path)
        {
            var query = path.IndexOfAny(['?', '#']);
            ev["Route"] = SafeLabel(query >= 0 ? path[..query] : path, 256);
        }

        return ev;
    }

    private void Publish(ProxyEvent ev)
    {
        try
        {
            EventSink(ev);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Admission event could not be sent ({ErrorType}).", ex.GetType().Name);
        }
    }

    private static void AddLimit(ProxyEvent ev, AdmissionReserveResult? limit)
    {
        if (limit is { Window: { } window, ResetAtUtc: { } reset })
        {
            ev["Window"] = window.ToString().ToLowerInvariant();
            ev["ResetAt"] = AdmissionWindows.Format(reset);
        }
    }

    private static string SafeLabel(string value, int maxLength = 128)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength && SafeLabelPattern().IsMatch(value) ? value : "(unrecognized)";
    }

    [GeneratedRegex("^[A-Za-z0-9._:/@+-]+$")]
    private static partial Regex SafeLabelPattern();
}

internal readonly record struct AdmissionBodyInfo(
    string? Model,
    long? OutputBound,
    bool OutputBoundInvalid,
    long? Choices = null,
    bool Ambiguous = false);

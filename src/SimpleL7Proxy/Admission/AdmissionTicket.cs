namespace SimpleL7Proxy.Admission;

/// <summary>Admission enforcement mode.</summary>
public enum AdmissionMode
{
    /// <summary>No admission checks. Existing proxy behavior is unchanged.</summary>
    Off,

    /// <summary>Evaluate and record every decision but never refuse a request.</summary>
    Observe,

    /// <summary>Refuse requests that fail admission before they are queued or dispatched.</summary>
    Enforce
}

internal enum AdmissionSlotState
{
    /// <summary>Reserved and not yet sent to a backend.</summary>
    Available,

    /// <summary>Sent to a backend; the outcome is not known yet.</summary>
    Dispatched,

    /// <summary>The backend accepted the work and the response is being returned.</summary>
    InFlight,

    /// <summary>The backend declined the work; only unreported downstream attempts remain charged.</summary>
    Declined,

    /// <summary>The outcome is unknown, so the full reservation remains charged.</summary>
    Retained,

    /// <summary>Closed with reported usage.</summary>
    Settled,

    /// <summary>Closed without provider work; the reservation was returned.</summary>
    Released
}

/// <summary>
/// Per-request admission state. One reservation slot covers one paid backend dispatch; the
/// number of slots is capped by the policy's <c>maxPaidAttempts</c>.
/// </summary>
public sealed class AdmissionTicket
{
    private readonly List<AdmissionSlotState> _slots = [];

    internal AdmissionTicket(
        string reservationId,
        AdmissionMode mode,
        string policyVersion,
        string callerAppId,
        string model,
        string operation,
        IReadOnlyList<AdmissionLedgerKey> keys,
        AdmissionAmount attemptAmount,
        int downstreamAttempts,
        int maxPaidAttempts,
        bool requiresPrice)
    {
        ReservationId = reservationId;
        Mode = mode;
        PolicyVersion = policyVersion;
        CallerAppId = callerAppId;
        Model = model;
        DispatchModel = model;
        Operation = operation;
        Keys = keys;
        AttemptAmount = attemptAmount;
        DownstreamAttempts = downstreamAttempts;
        MaxPaidAttempts = maxPaidAttempts;
        RequiresPrice = requiresPrice;
    }

    public string ReservationId { get; }
    public AdmissionMode Mode { get; }
    public string PolicyVersion { get; }

    /// <summary>
    /// The policy version that admitted the request. Every price quote and settlement for this
    /// request uses its prices, never a later policy; grants are still re-checked against the
    /// active policy at dispatch.
    /// </summary>
    internal AdmissionPolicy? PriceSnapshot { get; init; }
    public string CallerAppId { get; }

    /// <summary>The normalized model the request was admitted for.</summary>
    public string Model { get; }

    /// <summary>The normalized model approved for the current dispatch (differs from <see cref="Model"/> after an approved substitution).</summary>
    public string DispatchModel { get; internal set; }
    public string Operation { get; }
    public IReadOnlyList<AdmissionLedgerKey> Keys { get; }

    /// <summary>Upper-bound consumption of one provider attempt.</summary>
    public AdmissionAmount AttemptAmount { get; }

    /// <summary>Worst-case provider attempts behind one proxy dispatch.</summary>
    public int DownstreamAttempts { get; }

    /// <summary>Amount reserved per paid dispatch slot.</summary>
    public AdmissionAmount SlotAmount => AttemptAmount.Times(DownstreamAttempts);
    public int MaxPaidAttempts { get; }
    public bool RequiresPrice { get; }
    public long EstimatedInputTokens { get; init; }
    public long EstimatedOutputTokens { get; init; }

    /// <summary>Pseudonymous, caller-namespaced hash of the user attribute; never the raw value.</summary>
    internal string? UserKeySuffix { get; init; }
    public bool Completed { get; internal set; }
    public int SlotCount
    {
        get
        {
            lock (Gate)
            {
                return _slots.Count;
            }
        }
    }

    internal object Gate { get; } = new();
    internal List<AdmissionSlotState> Slots => _slots;

    /// <summary>The normalized model each slot was quoted and dispatched for; a slot is always settled as that model.</summary>
    internal List<string> SlotModels { get; } = [];

    internal AdmissionSlotState[] SnapshotSlots()
    {
        lock (Gate)
        {
            return [.. _slots];
        }
    }
}

namespace SimpleL7Proxy.Admission;

/// <summary>An amount of consumption. Unpriced amounts carry tokens only and are never counted as $0.</summary>
public readonly record struct AdmissionAmount(long Tokens, decimal Usd, bool Priced)
{
    public static AdmissionAmount operator +(AdmissionAmount a, AdmissionAmount b) =>
        new(a.Tokens + b.Tokens, a.Usd + b.Usd, a.Priced && b.Priced);

    public AdmissionAmount Times(int factor) => new(Tokens * factor, Usd * factor, Priced);
}

/// <summary>One accounting key and the limits that apply to it for this reservation.</summary>
public sealed record AdmissionLedgerKey(string Key, AdmissionLimits Limits);

/// <summary>
/// A reservation for one paid dispatch slot of one request. <see cref="ReservationId"/> plus
/// <see cref="Slot"/> is the idempotency key.
/// </summary>
public sealed record AdmissionReservationRequest(
    string ReservationId,
    int Slot,
    IReadOnlyList<AdmissionLedgerKey> Keys,
    AdmissionAmount Amount,
    DateTime TimestampUtc,
    string PolicyVersion,
    bool EnforceLimits);

public enum AdmissionReserveStatus
{
    Reserved,
    AlreadyReserved,
    LimitExceeded,
    Unpriced,
    Unavailable
}

public sealed record AdmissionReserveResult(
    AdmissionReserveStatus Status,
    string? Key = null,
    AdmissionWindow? Window = null,
    bool UsdLimit = false,
    DateTime? ResetAtUtc = null,
    string? Error = null)
{
    public static readonly AdmissionReserveResult Reserved = new(AdmissionReserveStatus.Reserved);
    public static readonly AdmissionReserveResult AlreadyReserved = new(AdmissionReserveStatus.AlreadyReserved);
}

/// <summary>How a reservation slot is closed.</summary>
public enum AdmissionSettlementKind
{
    /// <summary>Replace the reserved amount with reported usage (priced dollars only when reported usage is priced).</summary>
    Actual,

    /// <summary>Keep the reserved amount as consumed because the provider may have done work.</summary>
    Retained,

    /// <summary>Return the reserved amount because no provider work was dispatched or the provider declined the work.</summary>
    Released
}

/// <summary>
/// Accounting store for admission reservations.
/// </summary>
/// <remarks>
/// Implementations MUST make <see cref="TryReserveAsync"/> atomic across all keys and windows
/// (all keys are reserved or none are), idempotent per reservation ID and slot, and
/// <see cref="SettleAsync"/> exactly-once per reservation ID and slot. Settlement adjusts the
/// UTC hour, day and month buckets of the original reservation timestamp. A durable
/// implementation MUST share state across replicas and survive restarts, report
/// <see cref="IsDurable"/> as true, and return <see cref="AdmissionReserveStatus.Unavailable"/>
/// (never a successful reservation) when its backing store cannot confirm the reservation.
/// </remarks>
public interface IAdmissionLedger
{
    /// <summary>Short name used in admission events.</summary>
    string Name { get; }

    /// <summary>True only when state is shared across replicas and survives process restarts.</summary>
    bool IsDurable { get; }

    /// <summary>
    /// Atomically checks every key's hour, day and month limits and records the amount. When
    /// <see cref="AdmissionReservationRequest.EnforceLimits"/> is false the amount is recorded even
    /// if a limit would be exceeded, and the exceeded limit is still reported.
    /// </summary>
    Task<AdmissionReserveResult> TryReserveAsync(AdmissionReservationRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes one slot. Returns false when the slot is unknown or already settled; repeated
    /// settlement never changes recorded usage.
    /// </summary>
    Task<bool> SettleAsync(
        string reservationId,
        int slot,
        AdmissionSettlementKind kind,
        AdmissionAmount? actual = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Ledger used when the configured ledger cannot be created. Every reservation is refused.</summary>
public sealed class UnavailableAdmissionLedger : IAdmissionLedger
{
    private readonly string _reason;

    public UnavailableAdmissionLedger(string reason)
    {
        _reason = reason;
    }

    public string Name => "unavailable";

    public bool IsDurable => false;

    public Task<AdmissionReserveResult> TryReserveAsync(AdmissionReservationRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new AdmissionReserveResult(AdmissionReserveStatus.Unavailable, Error: _reason));

    public Task<bool> SettleAsync(
        string reservationId,
        int slot,
        AdmissionSettlementKind kind,
        AdmissionAmount? actual = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}

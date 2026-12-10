namespace SimpleL7Proxy.Admission;

/// <summary>
/// Process-local admission ledger for tests, single-replica evaluation and offline use.
/// </summary>
/// <remarks>
/// State is lost on restart and is not shared between replicas, so <see cref="IsDurable"/> is
/// false. Each replica enforces limits only against its own traffic, and every restart starts
/// from zero usage. Enforce mode refuses requests with <c>ledger_not_durable</c> unless
/// <c>Admission:AllowEphemeralLedger</c> is true.
/// </remarks>
public sealed class InMemoryAdmissionLedger : IAdmissionLedger
{
    private static readonly TimeSpan s_reservationRetention = TimeSpan.FromDays(35);
    private static readonly TimeSpan s_pruneInterval = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Dictionary<(string Key, AdmissionWindow Window, DateTime Start), Bucket> _buckets = new();
    private readonly Dictionary<(string Id, int Slot), Reservation> _reservations = new();
    private readonly TimeProvider _time;
    private DateTime _lastPruneUtc = DateTime.MinValue;

    public InMemoryAdmissionLedger()
        : this(TimeProvider.System)
    {
    }

    public InMemoryAdmissionLedger(TimeProvider time)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public string Name => "memory";

    public bool IsDurable => false;

    public Task<AdmissionReserveResult> TryReserveAsync(AdmissionReservationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Keys);
        if (request.Amount.Tokens < 0 || request.Amount.Usd < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Reservation amounts must not be negative.");
        }

        lock (_gate)
        {
            PruneIfDue();

            if (_reservations.ContainsKey((request.ReservationId, request.Slot)))
            {
                return Task.FromResult(AdmissionReserveResult.AlreadyReserved);
            }

            if (request.EnforceLimits && !request.Amount.Priced && request.Keys.Any(key => key.Limits.HasUsdLimit))
            {
                return Task.FromResult(new AdmissionReserveResult(AdmissionReserveStatus.Unpriced));
            }

            AdmissionReserveResult? exceeded = null;
            foreach (var key in request.Keys)
            {
                foreach (var window in AdmissionWindows.All)
                {
                    _buckets.TryGetValue((key.Key, window, AdmissionWindows.Start(window, request.TimestampUtc)), out var bucket);
                    var tokenLimit = key.Limits.TokenLimit(window);
                    var usdLimit = key.Limits.UsdLimit(window);
                    var tokensExceeded = tokenLimit.HasValue && (bucket?.Tokens ?? 0) + request.Amount.Tokens > tokenLimit.Value;
                    var usdExceeded = usdLimit.HasValue && request.Amount.Priced && (bucket?.Usd ?? 0) + request.Amount.Usd > usdLimit.Value;
                    if (exceeded is null && (tokensExceeded || usdExceeded))
                    {
                        exceeded = new AdmissionReserveResult(
                            AdmissionReserveStatus.LimitExceeded,
                            key.Key,
                            window,
                            UsdLimit: usdExceeded && !tokensExceeded,
                            ResetAtUtc: AdmissionWindows.End(window, request.TimestampUtc));
                    }
                }
            }

            if (exceeded is not null && request.EnforceLimits)
            {
                return Task.FromResult(exceeded);
            }

            var keys = request.Keys.Select(key => key.Key).Distinct(StringComparer.Ordinal).ToArray();
            Apply(keys, request.TimestampUtc, request.Amount, sign: 1);
            _reservations[(request.ReservationId, request.Slot)] = new Reservation(keys, request.TimestampUtc, request.Amount);
            return Task.FromResult(exceeded ?? AdmissionReserveResult.Reserved);
        }
    }

    public Task<bool> SettleAsync(
        string reservationId,
        int slot,
        AdmissionSettlementKind kind,
        AdmissionAmount? actual = null,
        CancellationToken cancellationToken = default)
    {
        if (kind == AdmissionSettlementKind.Actual && actual is null)
        {
            throw new ArgumentNullException(nameof(actual), "Actual settlement requires reported usage.");
        }

        lock (_gate)
        {
            if (!_reservations.TryGetValue((reservationId, slot), out var reservation) || reservation.Settled)
            {
                return Task.FromResult(false);
            }

            reservation.Settled = true;
            switch (kind)
            {
                case AdmissionSettlementKind.Released:
                    Apply(reservation.Keys, reservation.TimestampUtc, reservation.Amount, sign: -1);
                    break;

                case AdmissionSettlementKind.Actual:
                    var reported = actual!.Value;
                    var usdDelta = reported.Priced && reservation.Amount.Priced ? reported.Usd - reservation.Amount.Usd : 0m;
                    var delta = new AdmissionAmount(reported.Tokens - reservation.Amount.Tokens, usdDelta, reservation.Amount.Priced);
                    Apply(reservation.Keys, reservation.TimestampUtc, delta, sign: 1);
                    break;
            }

            return Task.FromResult(true);
        }
    }

    /// <summary>Returns recorded usage for one key and window, for diagnostics and tests.</summary>
    public (long Tokens, decimal Usd, long UnpricedTokens) GetUsage(string key, AdmissionWindow window, DateTime timestampUtc)
    {
        lock (_gate)
        {
            return _buckets.TryGetValue((key, window, AdmissionWindows.Start(window, timestampUtc)), out var bucket)
                ? (bucket.Tokens, bucket.Usd, bucket.UnpricedTokens)
                : (0, 0m, 0);
        }
    }

    /// <summary>Returns the number of tracked reservation slots, for diagnostics and tests.</summary>
    public int ReservationCount
    {
        get
        {
            lock (_gate)
            {
                return _reservations.Count;
            }
        }
    }

    private void Apply(IReadOnlyList<string> keys, DateTime timestampUtc, AdmissionAmount amount, int sign)
    {
        foreach (var key in keys)
        {
            foreach (var window in AdmissionWindows.All)
            {
                var bucketKey = (key, window, AdmissionWindows.Start(window, timestampUtc));
                if (!_buckets.TryGetValue(bucketKey, out var bucket))
                {
                    bucket = new Bucket();
                    _buckets[bucketKey] = bucket;
                }

                bucket.Tokens = Math.Max(0, bucket.Tokens + (sign * amount.Tokens));
                if (amount.Priced)
                {
                    bucket.Usd = Math.Max(0m, bucket.Usd + (sign * amount.Usd));
                }
                else
                {
                    bucket.UnpricedTokens = Math.Max(0, bucket.UnpricedTokens + (sign * amount.Tokens));
                }
            }
        }
    }

    private void PruneIfDue()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (now - _lastPruneUtc < s_pruneInterval)
        {
            return;
        }

        _lastPruneUtc = now;
        foreach (var bucketKey in _buckets.Keys.Where(k => AdmissionWindows.End(k.Window, k.Start) < now).ToList())
        {
            _buckets.Remove(bucketKey);
        }

        foreach (var reservationKey in _reservations.Where(r => now - r.Value.TimestampUtc > s_reservationRetention).Select(r => r.Key).ToList())
        {
            _reservations.Remove(reservationKey);
        }
    }

    private sealed class Bucket
    {
        public long Tokens;
        public decimal Usd;
        public long UnpricedTokens;
    }

    private sealed class Reservation(IReadOnlyList<string> keys, DateTime timestampUtc, AdmissionAmount amount)
    {
        public IReadOnlyList<string> Keys { get; } = keys;
        public DateTime TimestampUtc { get; } = timestampUtc;
        public AdmissionAmount Amount { get; } = amount;
        public bool Settled { get; set; }
    }
}

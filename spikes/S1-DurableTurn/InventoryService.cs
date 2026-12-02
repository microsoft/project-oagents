namespace Spikes.DurableTurn;

/// <summary>
/// A fake inventory system outside the cluster. Its reservations are idempotent, as real APIs make them with idempotency
/// keys: a repeated request with the same key returns the original reservation instead of creating another.
/// </summary>
/// <remarks>Every silo gets the same instance, as every silo would reach the same external service.</remarks>
public sealed class InventoryService
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _reservations = [];
    private int _requests;

    /// <summary>How often a reservation was requested.</summary>
    public int Requests
    {
        get
        {
            lock (_lock)
            {
                return _requests;
            }
        }
    }

    /// <summary>How many reservations exist: at most one per idempotency key.</summary>
    public int Reservations
    {
        get
        {
            lock (_lock)
            {
                return _reservations.Count;
            }
        }
    }

    /// <summary>Reserves one pair of <paramref name="sku"/>, once per <paramref name="idempotencyKey"/>.</summary>
    public string Reserve(string idempotencyKey, string sku)
    {
        lock (_lock)
        {
            _requests++;
            if (!_reservations.TryGetValue(idempotencyKey, out var reservation))
            {
                reservation = $"R-{_reservations.Count + 1} ({sku})";
                _reservations.Add(idempotencyKey, reservation);
            }

            return reservation;
        }
    }
}

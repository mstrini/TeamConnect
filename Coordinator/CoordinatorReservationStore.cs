using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>A shared reservation note and who last changed it.</summary>
public sealed record CoordinatorReservation(string Message, string UpdatedBy, DateTimeOffset? UpdatedAt);

public sealed class CoordinatorReservationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<Guid, CoordinatorReservation> _reservations;

    public CoordinatorReservationStore(string filePath)
    {
        _filePath = filePath;
        _reservations = File.Exists(filePath) ? Parse(File.ReadAllText(filePath)) : [];
    }

    public IReadOnlyDictionary<Guid, CoordinatorReservation> GetAll() => new Dictionary<Guid, CoordinatorReservation>(_reservations);

    /// <summary>Sets or (with an empty message) clears the note; returns the stored state, or null when cleared.</summary>
    public async Task<CoordinatorReservation?> SetAsync(Guid machineId, string message, string updatedBy, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var updated = new Dictionary<Guid, CoordinatorReservation>(_reservations);
            CoordinatorReservation? reservation = null;
            if (string.IsNullOrWhiteSpace(message))
                updated.Remove(machineId);
            else
                updated[machineId] = reservation = new CoordinatorReservation(message, updatedBy, DateTimeOffset.UtcNow);

            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var temporaryPath = _filePath + ".tmp";
            await using (var stream = File.Create(temporaryPath))
                await JsonSerializer.SerializeAsync(stream, updated, JsonOptions, cancellationToken);
            File.Move(temporaryPath, _filePath, overwrite: true);
            _reservations = updated;
            return reservation;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Reads the current format and the older one, where each machine id mapped to the message text only.</summary>
    private static Dictionary<Guid, CoordinatorReservation> Parse(string json)
    {
        var result = new Dictionary<Guid, CoordinatorReservation>();
        if (JsonNode.Parse(json) is not JsonObject entries)
            return result;
        foreach (var (key, value) in entries)
        {
            if (!Guid.TryParse(key, out var machineId) || value is null)
                continue;
            var reservation = value.GetValueKind() == JsonValueKind.String
                ? new CoordinatorReservation(value.GetValue<string>(), "", null)
                : value.Deserialize<CoordinatorReservation>();
            if (reservation is not null && !string.IsNullOrWhiteSpace(reservation.Message))
                result[machineId] = reservation with { UpdatedBy = reservation.UpdatedBy ?? "" };
        }
        return result;
    }
}

using System.Text.Json;

public sealed class CoordinatorReservationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<Guid, string> _messages;

    public CoordinatorReservationStore(string filePath)
    {
        _filePath = filePath;
        _messages = File.Exists(filePath)
            ? JsonSerializer.Deserialize<Dictionary<Guid, string>>(File.ReadAllText(filePath)) ?? []
            : [];
    }

    public IReadOnlyDictionary<Guid, string> GetAll() => new Dictionary<Guid, string>(_messages);

    public async Task SetAsync(Guid machineId, string message, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var updatedMessages = new Dictionary<Guid, string>(_messages);
            if (string.IsNullOrWhiteSpace(message))
                updatedMessages.Remove(machineId);
            else
                updatedMessages[machineId] = message;

            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var temporaryPath = _filePath + ".tmp";
            await using (var stream = File.Create(temporaryPath))
                await JsonSerializer.SerializeAsync(stream, updatedMessages, JsonOptions, cancellationToken);
            File.Move(temporaryPath, _filePath, overwrite: true);
            _messages = updatedMessages;
        }
        finally
        {
            _gate.Release();
        }
    }
}

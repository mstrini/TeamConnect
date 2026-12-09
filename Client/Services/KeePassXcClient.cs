using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TeamConnect.Client.Services;

/// <summary>A login from KeePassXC. The password is only held in memory and never written anywhere.</summary>
public sealed record KeePassXcEntry(string Uuid, string Title, string UserName, string Password, string Group);

/// <summary>KeePassXC could not answer; the message says why in words for the user.</summary>
public sealed class KeePassXcException(string message) : Exception(message);

/// <summary>
/// Asks KeePassXC for logins through its browser integration: the local named pipe and encrypted protocol that the
/// KeePassXC-Browser extensions use (https://github.com/keepassxreboot/keepassxc-browser, keepassxc-protocol.md).
/// The first time, KeePassXC asks the user to allow TeamConnect and to name the connection; that association (a name
/// and a key pair) is kept in KeePassXC.json, its secret key encrypted for the Windows user (DPAPI). KeePassXC also asks
/// before it hands out an entry, unless the user ticked "remember" there.
/// </summary>
internal sealed class KeePassXcClient : IAsyncDisposable
{
    private static readonly string PipeName = $"org.keepassxc.KeePassXC.BrowserServer_{Environment.UserName}";
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(5);
    // Associating and handing out entries can wait for the user to answer a KeePassXC dialog.
    private static readonly TimeSpan UserTimeout = TimeSpan.FromMinutes(2);

    private readonly NamedPipeClientStream _pipe;
    private readonly string _clientId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
    private readonly byte[] _secretKey = new byte[32];
    private readonly byte[] _publicKey = new byte[32];
    private NaCl.Curve25519XSalsa20Poly1305? _box;

    private KeePassXcClient(NamedPipeClientStream pipe)
    {
        _pipe = pipe;
        NaCl.Curve25519XSalsa20Poly1305.KeyPair(_secretKey, _publicKey);
    }

    /// <summary>Connects to KeePassXC and exchanges session keys.</summary>
    public static async Task<KeePassXcClient> ConnectAsync(CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync((int)ShortTimeout.TotalMilliseconds, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            await pipe.DisposeAsync();
            throw new KeePassXcException("KeePassXC is not running, or its browser integration is off (KeePassXC: Tools → Settings → Browser Integration → Enable browser integration).");
        }

        var client = new KeePassXcClient(pipe);
        try
        {
            await client.ExchangeKeysAsync(cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Returns the logins KeePassXC finds for the URL, after making sure TeamConnect is associated (KeePassXC asks the
    /// user the first time). If the database is locked, KeePassXC shows its unlock dialog.
    /// </summary>
    public async Task<IReadOnlyList<KeePassXcEntry>> GetLoginsAsync(string url, CancellationToken cancellationToken)
    {
        var association = await EnsureAssociationAsync(cancellationToken);
        var response = await SendEncryptedAsync(new JsonObject
        {
            ["action"] = "get-logins",
            ["url"] = url,
            ["submitUrl"] = url,
            ["keys"] = new JsonArray(new JsonObject { ["id"] = association.Id, ["key"] = association.IdPublicKey })
        }, UserTimeout, cancellationToken, triggerUnlock: true, allowedErrors: [NoLoginsFound]);
        if (response is null)
            return [];
        return (response["entries"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(entry => new KeePassXcEntry(
                (string?)entry["uuid"] ?? "",
                (string?)entry["name"] ?? "",
                (string?)entry["login"] ?? "",
                (string?)entry["password"] ?? "",
                (string?)entry["group"] ?? ""))
            .ToList();
    }

    public async ValueTask DisposeAsync()
    {
        _box?.Dispose();
        CryptographicOperations.ZeroMemory(_secretKey);
        await _pipe.DisposeAsync();
    }

    // Protocol ------------------------------------------------------------------------------------------------

    private const int DatabaseNotOpened = 1, AssociationFailed = 8, NoLoginsFound = 15;

    private async Task ExchangeKeysAsync(CancellationToken cancellationToken)
    {
        var nonce = RandomNumberGenerator.GetBytes(24);
        var response = await ExchangeAsync(new JsonObject
        {
            ["action"] = "change-public-keys",
            ["publicKey"] = Convert.ToBase64String(_publicKey),
            ["nonce"] = Convert.ToBase64String(nonce),
            ["clientID"] = _clientId
        }, "change-public-keys", ShortTimeout, cancellationToken);
        ThrowOnError(response, []);
        CheckNonce(response, nonce);
        var hostKey = Convert.FromBase64String((string?)response["publicKey"] ?? throw new KeePassXcException("KeePassXC sent no public key."));
        _box = new NaCl.Curve25519XSalsa20Poly1305(_secretKey, hostKey);
    }

    private async Task<KeePassXcAssociation> EnsureAssociationAsync(CancellationToken cancellationToken)
    {
        if (KeePassXcAssociationStore.Load() is { } stored)
        {
            var test = await SendEncryptedAsync(new JsonObject
            {
                ["action"] = "test-associate",
                ["id"] = stored.Id,
                ["key"] = stored.IdPublicKey
            }, UserTimeout, cancellationToken, triggerUnlock: true, allowedErrors: [AssociationFailed]);
            if (test is not null)
                return stored;
        }

        // Not associated (first use, or the user removed TeamConnect in KeePassXC): KeePassXC asks the user now.
        var identity = new byte[32];
        var identityPublic = new byte[32];
        NaCl.Curve25519XSalsa20Poly1305.KeyPair(identity, identityPublic);
        var response = await SendEncryptedAsync(new JsonObject
        {
            ["action"] = "associate",
            ["key"] = Convert.ToBase64String(_publicKey),
            ["idKey"] = Convert.ToBase64String(identityPublic)
        }, UserTimeout, cancellationToken, triggerUnlock: true, allowedErrors: [])
            ?? throw new KeePassXcException("KeePassXC did not allow the connection.");
        CryptographicOperations.ZeroMemory(identity);
        var association = new KeePassXcAssociation((string?)response["id"] ?? throw new KeePassXcException("KeePassXC sent no connection name."),
            Convert.ToBase64String(identityPublic));
        KeePassXcAssociationStore.Save(association);
        return association;
    }

    /// <summary>Sends an encrypted request; returns the decrypted response, or null for one of the allowed error codes.</summary>
    private async Task<JsonObject?> SendEncryptedAsync(JsonObject request, TimeSpan timeout, CancellationToken cancellationToken,
        bool triggerUnlock, int[] allowedErrors)
    {
        var action = (string)request["action"]!;
        var nonce = RandomNumberGenerator.GetBytes(24);
        request["nonce"] = Convert.ToBase64String(nonce);
        request["clientID"] = _clientId;
        var envelope = new JsonObject
        {
            ["action"] = action,
            ["message"] = Convert.ToBase64String(Encrypt(Encoding.UTF8.GetBytes(request.ToJsonString()), nonce)),
            ["nonce"] = Convert.ToBase64String(nonce),
            ["clientID"] = _clientId
        };
        if (triggerUnlock)
            envelope["triggerUnlock"] = "true";

        var response = await ExchangeAsync(envelope, action, timeout, cancellationToken);
        if (ThrowOnError(response, allowedErrors))
            return null;
        CheckNonce(response, nonce);
        var plain = Decrypt(Convert.FromBase64String((string?)response["message"] ?? throw new KeePassXcException("KeePassXC sent an empty answer.")),
            Convert.FromBase64String((string)response["nonce"]!));
        var message = JsonNode.Parse(plain) as JsonObject ?? throw new KeePassXcException("KeePassXC sent an unreadable answer.");
        CheckNonce(message, nonce);
        if (ThrowOnError(message, allowedErrors))
            return null;
        return message;
    }

    /// <summary>Returns true for an allowed error code; throws for any other error.</summary>
    private static bool ThrowOnError(JsonObject response, int[] allowedErrors)
    {
        if (response["errorCode"] is not { } codeNode)
            return false;
        var code = int.TryParse(codeNode.ToString(), out var parsed) ? parsed : -1;
        if (allowedErrors.Contains(code))
            return true;
        throw new KeePassXcException(code == DatabaseNotOpened
            ? "The KeePassXC database is locked. Unlock it and try again."
            : $"KeePassXC: {(string?)response["error"] ?? $"error {code}"}");
    }

    /// <summary>KeePassXC answers with the request's nonce incremented by one (little-endian), proving it is a reply to it.</summary>
    private static void CheckNonce(JsonObject response, byte[] requestNonce)
    {
        var expected = (byte[])requestNonce.Clone();
        for (var index = 0; index < expected.Length && ++expected[index] == 0; index++) { }
        if ((string?)response["nonce"] != Convert.ToBase64String(expected))
            throw new KeePassXcException("KeePassXC sent an answer that does not match the request.");
    }

    private byte[] Encrypt(byte[] message, byte[] nonce)
    {
        // libsodium's crypto_box_easy layout, as KeePassXC expects it: MAC, then ciphertext.
        var output = new byte[16 + message.Length];
        _box!.Encrypt(output.AsSpan(16), output.AsSpan(0, 16), message, nonce);
        return output;
    }

    private string Decrypt(byte[] box, byte[] nonce)
    {
        if (box.Length < 16)
            throw new KeePassXcException("KeePassXC sent a damaged answer.");
        var output = new byte[box.Length - 16];
        if (!_box!.TryDecrypt(output, box.AsSpan(16), box.AsSpan(0, 16), nonce))
            throw new KeePassXcException("KeePassXC's answer could not be decrypted.");
        try
        {
            return Encoding.UTF8.GetString(output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(output);
        }
    }

    /// <summary>
    /// Writes one JSON message and reads until a complete JSON reply with the same action arrives. Messages are plain
    /// JSON without framing; KeePassXC also pushes notifications (e.g. "database-locked"), which are skipped.
    /// </summary>
    private async Task<JsonObject> ExchangeAsync(JsonObject request, string action, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            var bytes = Encoding.UTF8.GetBytes(request.ToJsonString());
            await _pipe.WriteAsync(bytes, timeoutSource.Token);
            await _pipe.FlushAsync(timeoutSource.Token);

            var received = new MemoryStream();
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await _pipe.ReadAsync(buffer, timeoutSource.Token);
                if (read == 0)
                    throw new KeePassXcException("KeePassXC closed the connection.");
                received.Write(buffer, 0, read);
                foreach (var message in TakeCompleteMessages(received))
                {
                    if ((string?)message["action"] == action)
                        return message;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new KeePassXcException("KeePassXC did not answer in time.");
        }
        catch (IOException)
        {
            throw new KeePassXcException("The connection to KeePassXC was interrupted.");
        }
    }

    /// <summary>Removes and returns the complete JSON objects at the start of the buffer.</summary>
    private static List<JsonObject> TakeCompleteMessages(MemoryStream received)
    {
        var messages = new List<JsonObject>();
        var data = received.ToArray();
        var offset = 0;
        while (offset < data.Length)
        {
            var reader = new Utf8JsonReader(data.AsSpan(offset), isFinalBlock: false, state: default);
            try
            {
                if (!JsonDocument.TryParseValue(ref reader, out var document))
                    break;
                using (document)
                {
                    if (JsonNode.Parse(document.RootElement.GetRawText()) is JsonObject message)
                        messages.Add(message);
                }
                offset += (int)reader.BytesConsumed;
                while (offset < data.Length && data[offset] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')
                    offset++;
            }
            catch (JsonException)
            {
                throw new KeePassXcException("KeePassXC sent an unreadable answer.");
            }
        }
        received.SetLength(0);
        received.Write(data, offset, data.Length - offset);
        return messages;
    }
}

/// <summary>
/// TeamConnect's association with KeePassXC: the name the user gave it there, and the identity key. Although the
/// protocol calls it a public key, it is what proves to KeePassXC that a request comes from TeamConnect, so it is kept
/// secret.
/// </summary>
internal sealed record KeePassXcAssociation(string Id, string IdPublicKey);

/// <summary>Keeps the association in KeePassXC.json; the identity key is encrypted for the current Windows user (DPAPI).</summary>
internal static class KeePassXcAssociationStore
{
    private static string FilePath => AppDataPaths.GetFilePath("KeePassXC.json");

    private sealed class StoredAssociation
    {
        public string Id { get; set; } = "";
        public string ProtectedIdKey { get; set; } = "";
    }

    public static KeePassXcAssociation? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var stored = JsonSerializer.Deserialize<StoredAssociation>(File.ReadAllText(FilePath));
            if (stored is null || stored.Id.Length == 0 || stored.ProtectedIdKey.Length == 0) return null;
            var idKey = ProtectedData.Unprotect(Convert.FromBase64String(stored.ProtectedIdKey), null, DataProtectionScope.CurrentUser);
            return new KeePassXcAssociation(stored.Id, Convert.ToBase64String(idKey));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or CryptographicException)
        {
            return null; // Associate again.
        }
    }

    public static void Save(KeePassXcAssociation association)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var stored = new StoredAssociation
        {
            Id = association.Id,
            ProtectedIdKey = Convert.ToBase64String(ProtectedData.Protect(Convert.FromBase64String(association.IdPublicKey), null, DataProtectionScope.CurrentUser))
        };
        var tempPath = FilePath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tempPath, FilePath, true);
    }
}

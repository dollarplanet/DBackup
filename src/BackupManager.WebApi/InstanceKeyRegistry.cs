using System.Security.Cryptography;
using System.Text;
using BackupManager.Contracts;

namespace BackupManager.WebApi;

public sealed class InstanceKeyRegistry
{
    private const string KeySuffix = "_KEY";
    private readonly Dictionary<string, byte[]> _keyHashes;
    private readonly byte[] _dummyHash = new byte[32];

    public InstanceKeyRegistry(IReadOnlyDictionary<string, byte[]> keyHashes)
    {
        _keyHashes = new Dictionary<string, byte[]>(keyHashes, StringComparer.OrdinalIgnoreCase);
    }

    public int Count => _keyHashes.Count;

    public IReadOnlyCollection<string> Instances => _keyHashes.Keys;

    public static InstanceKeyRegistry FromDotEnv(IReadOnlyDictionary<string, string> variables)
    {
        var hashes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in variables)
        {
            if (!name.EndsWith(KeySuffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var instancePart = name[..^KeySuffix.Length];
            if (string.IsNullOrEmpty(instancePart) ||
                !UploadProtocol.TryNormalizeInstanceName(instancePart, out var instance))
            {
                throw new InvalidOperationException(
                    $"Variabel '{name}' harus memakai format NAMAINSTANCE_KEY dengan nama instance yang valid.");
            }

            var key = value.Trim();
            if (key.Length == 0)
            {
                throw new InvalidOperationException($"API key untuk instance '{instance}' pada variabel '{name}' kosong.");
            }

            if (!hashes.TryAdd(instance, HashKey(key)))
            {
                throw new InvalidOperationException(
                    $"Instance '{instance}' memiliki lebih dari satu variabel API key. Gunakan satu variabel per instance.");
            }
        }

        return new InstanceKeyRegistry(hashes);
    }

    public bool IsAuthorized(string instance, string? suppliedKey)
    {
        if (!UploadProtocol.TryNormalizeInstanceName(instance, out var normalized) ||
            string.IsNullOrEmpty(suppliedKey))
        {
            return false;
        }

        var candidateHash = HashKey(suppliedKey);
        var expectedHash = _keyHashes.TryGetValue(normalized, out var stored) ? stored : _dummyHash;
        var matches = CryptographicOperations.FixedTimeEquals(candidateHash, expectedHash);
        return matches && _keyHashes.ContainsKey(normalized);
    }

    private static byte[] HashKey(string key)
        => SHA256.HashData(Encoding.UTF8.GetBytes(key));
}

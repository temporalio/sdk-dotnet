namespace Temporalio.Tests.History;

using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using Temporalio.Api.Common.V1;
using Temporalio.Converters;
using Temporalio.Worker;

public sealed class HistoryInMemoryStorage
{
    private const string SupportedDriver =
        "Temporalio.Tests.Worker.ExternalStorageEndToEndTests+InMemoryStorageDriver";

    private static readonly AsyncLocal<HistoryInMemoryStorage?> ReplayRegistry = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly List<Driver> drivers = new();

    public static void Observe(
        IStorageDriver driver,
        Func<IReadOnlyDictionary<string, byte[]>> snapshot,
        Action<IReadOnlyDictionary<string, byte[]>> restore)
    {
        var registry = ReplayRegistry.Value ?? HistoryCapture.Current.Value?.Storage;
        if (registry == null)
        {
            return;
        }
        if (driver.GetType().FullName != SupportedDriver || driver.Type != "test.inmemory")
        {
            throw new InvalidOperationException("Unreviewed in-memory driver implementation");
        }
        if (registry.drivers.Any(existing => existing.Name == driver.Name))
        {
            throw new InvalidOperationException($"Ambiguous in-memory driver name: {driver.Name}");
        }
        registry.drivers.Add(new(driver.Name, driver.Type, SupportedDriver, snapshot, restore));
    }

    public static WorkflowReplayer Reconstruct(string directory, string descriptorJson, string factory)
    {
        using var document = JsonDocument.Parse(descriptorJson);
        var images = Load(directory, document.RootElement);
        if (ReplayRegistry.Value != null)
        {
            throw new InvalidOperationException("Nested in-memory replay scopes are unsupported");
        }
        var registry = new HistoryInMemoryStorage();
        ReplayRegistry.Value = registry;
        try
        {
            var parts = factory.Split(':');
            var method = typeof(HistoryInMemoryStorage).Assembly.GetType(parts[0], throwOnError: true)!.
                GetMethod(parts[1], BindingFlags.Public | BindingFlags.Static) ??
                throw new InvalidOperationException("Missing original storage replay factory");
            var replayer = method.Invoke(null, null) as WorkflowReplayer ??
                throw new InvalidOperationException("Storage factory returned an incompatible replayer");
            if (registry.drivers.Count != images.Count)
            {
                throw new InvalidOperationException("Factory did not create every original in-memory driver");
            }
            foreach (var driver in registry.drivers)
            {
                var image = images.SingleOrDefault(image => image.Name == driver.Name) ??
                    throw new InvalidOperationException($"Missing snapshot for driver {driver.Name}");
                if (image.Type != driver.Type || image.Implementation != driver.Implementation)
                {
                    throw new InvalidOperationException("Original in-memory driver configuration mismatch");
                }
                driver.Restore(image.Claims);
            }
            return replayer;
        }
        finally
        {
            ReplayRegistry.Value = null;
        }
    }

    internal static EncodedSnapshot Encode(IReadOnlyCollection<DriverImage> images)
    {
        if (images.Select(image => image.Name).Distinct(StringComparer.Ordinal).Count() != images.Count)
        {
            throw new InvalidOperationException("Ambiguous in-memory driver images");
        }
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var encoded = images.OrderBy(image => image.Name, StringComparer.Ordinal).Select(image => new
        {
            name = image.Name,
            type = image.Type,
            implementation = image.Implementation,
            claims = image.Claims.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
            {
                var hash = Hash(pair.Value);
                var filename = $"storage/{hash}.payload";
                files[filename] = pair.Value;
                return new { key = pair.Key, file = filename, sha256 = hash, size = pair.Value.Length };
            }).ToArray(),
        }).ToArray();
        var index = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, drivers = encoded }, JsonOptions);
        files.Add("in-memory-storage.json", index);
        return new(
            new { version = 1, file = "in-memory-storage.json", sha256 = Hash(index) },
            files);
    }

    internal static List<DriverImage> Load(string directory, JsonElement descriptor)
    {
        RequireShape(descriptor, "version", "file", "sha256");
        if (descriptor.GetProperty("version").GetInt32() != 1 ||
            descriptor.GetProperty("file").GetString() != "in-memory-storage.json")
        {
            throw new InvalidOperationException("Unsupported in-memory storage descriptor");
        }
        var index = ReadArtifact(directory, "in-memory-storage.json", descriptor.GetProperty("sha256").GetString()!);
        using var document = JsonDocument.Parse(index);
        RequireShape(document.RootElement, "version", "drivers");
        if (document.RootElement.GetProperty("version").GetInt32() != 1)
        {
            throw new InvalidOperationException("Unsupported in-memory storage snapshot");
        }
        var result = new List<DriverImage>();
        foreach (var driver in document.RootElement.GetProperty("drivers").EnumerateArray())
        {
            RequireShape(driver, "name", "type", "implementation", "claims");
            var name = driver.GetProperty("name").GetString()!;
            var type = driver.GetProperty("type").GetString()!;
            var implementation = driver.GetProperty("implementation").GetString()!;
            if (string.IsNullOrEmpty(name) || result.Any(image => image.Name == name) ||
                type != "test.inmemory" || implementation != SupportedDriver)
            {
                throw new InvalidOperationException("Ambiguous or unreviewed in-memory driver");
            }
            var claims = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var claim in driver.GetProperty("claims").EnumerateArray())
            {
                RequireShape(claim, "key", "file", "sha256", "size");
                var hash = claim.GetProperty("sha256").GetString()!;
                var filename = claim.GetProperty("file").GetString()!;
                if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigitLower) ||
                    filename != $"storage/{hash}.payload")
                {
                    throw new InvalidOperationException("Invalid storage payload path/hash");
                }
                var bytes = ReadArtifact(directory, filename, hash);
                if (bytes.Length != claim.GetProperty("size").GetInt32())
                {
                    throw new InvalidOperationException("Storage payload size mismatch");
                }
                // The original driver stores Payload objects, not decoded application values.
                _ = Payload.Parser.ParseFrom(bytes);
                var key = claim.GetProperty("key").GetString()!;
                if (string.IsNullOrEmpty(key) || !claims.TryAdd(key, bytes))
                {
                    throw new InvalidOperationException("Ambiguous storage claim key");
                }
            }
            result.Add(new(name, type, implementation, claims));
        }
        if (result.Count == 0)
        {
            throw new InvalidOperationException("Empty storage snapshot");
        }
        return result;
    }

    internal EncodedSnapshot? Snapshot() => drivers.Count == 0 ? null :
        Encode(drivers.Select(driver => new DriverImage(
            driver.Name, driver.Type, driver.Implementation, driver.Snapshot())).ToArray());

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void RequireShape(JsonElement element, params string[] fields)
    {
        var names = element.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Length != fields.Length || !new HashSet<string>(names, StringComparer.Ordinal).SetEquals(fields))
        {
            throw new InvalidOperationException("Ambiguous or unsupported storage metadata");
        }
    }

    private static byte[] ReadArtifact(string directory, string relative, string expected)
    {
        var path = Path.GetFullPath(Path.Combine(directory, relative));
        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(root, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Storage path escapes its case");
        }
        for (var entry = new FileInfo(path) as FileSystemInfo;
            entry != null && entry.FullName != Path.TrimEndingDirectorySeparator(root);
            entry = entry is FileInfo file ? file.Directory : ((DirectoryInfo)entry).Parent)
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Storage artifact links are unsupported");
            }
        }
        var bytes = File.ReadAllBytes(path);
        if (Hash(bytes) != expected)
        {
            throw new InvalidOperationException("Storage artifact checksum mismatch");
        }
        return bytes;
    }

    internal sealed record DriverImage(
        string Name, string Type, string Implementation, IReadOnlyDictionary<string, byte[]> Claims);

    internal sealed record EncodedSnapshot(object Descriptor, IReadOnlyDictionary<string, byte[]> Files);

    private sealed record Driver(
        string Name,
        string Type,
        string Implementation,
        Func<IReadOnlyDictionary<string, byte[]>> Snapshot,
        Action<IReadOnlyDictionary<string, byte[]>> Restore);
}

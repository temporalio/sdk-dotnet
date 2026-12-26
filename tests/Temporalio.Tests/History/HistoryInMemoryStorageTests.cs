namespace Temporalio.Tests.History;

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Temporalio.Api.Common.V1;
using Xunit;

public sealed class HistoryInMemoryStorageTests
{
    [Fact]
    public void Snapshot_PreservesPayloadProtobufAndClaimKeys()
    {
        var snapshot = Example();
        var directory = Write(snapshot);
        try
        {
            var images = HistoryInMemoryStorage.Load(directory, JsonSerializer.SerializeToElement(snapshot.Descriptor));
            var payload = Assert.Single(images).Claims["original-claim-key"];
            Assert.Equal(snapshot.Files.Single(pair => pair.Key.EndsWith(".payload", StringComparison.Ordinal)).Value, payload);
            Assert.Equal("untouched", Payload.Parser.ParseFrom(payload).Data.ToStringUtf8());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Snapshot_MissingOrTamperedPayloadFailsClosed(bool remove)
    {
        var snapshot = Example();
        var directory = Write(snapshot);
        try
        {
            var filename = snapshot.Files.Keys.Single(key => key.EndsWith(".payload", StringComparison.Ordinal));
            if (remove)
            {
                File.Delete(Path.Combine(directory, filename));
            }
            else
            {
                File.WriteAllBytes(Path.Combine(directory, filename), new byte[] { 1, 2, 3 });
            }
            Assert.ThrowsAny<Exception>(() =>
                HistoryInMemoryStorage.Load(directory, JsonSerializer.SerializeToElement(snapshot.Descriptor)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Snapshot_TamperedIndexFailsClosed()
    {
        var snapshot = Example();
        var directory = Write(snapshot);
        try
        {
            File.WriteAllText(Path.Combine(directory, "in-memory-storage.json"), "{}");
            Assert.Throws<InvalidOperationException>(() =>
                HistoryInMemoryStorage.Load(directory, JsonSerializer.SerializeToElement(snapshot.Descriptor)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Snapshot_DuplicateClaimsFailEvenWithUpdatedIndexHash()
    {
        var snapshot = Example();
        var directory = Write(snapshot);
        try
        {
            var index = JsonNode.Parse(snapshot.Files["in-memory-storage.json"])!;
            var claims = index["drivers"]![0]!["claims"]!.AsArray();
            claims.Add(claims[0]!.DeepClone());
            var bytes = JsonSerializer.SerializeToUtf8Bytes(index);
            File.WriteAllBytes(Path.Combine(directory, "in-memory-storage.json"), bytes);
            var descriptor = JsonSerializer.SerializeToElement(new
            {
                version = 1,
                file = "in-memory-storage.json",
                sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            });
            Assert.Throws<InvalidOperationException>(() => HistoryInMemoryStorage.Load(directory, descriptor));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Snapshot_AmbiguousDriversFailClosed()
    {
        var image = Image();
        Assert.Throws<InvalidOperationException>(() => HistoryInMemoryStorage.Encode(new[] { image, image }));
    }

    [Fact]
    public void Reconstruction_RequiresTheOriginalDriverFromTheFactory()
    {
        var snapshot = Example();
        var directory = Write(snapshot);
        try
        {
            Assert.Throws<InvalidOperationException>(() => HistoryInMemoryStorage.Reconstruct(
                directory, JsonSerializer.Serialize(snapshot.Descriptor), HistoryFactories.KitchenSink));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static HistoryInMemoryStorage.DriverImage Image() => new(
        "mem",
        "test.inmemory",
        "Temporalio.Tests.Worker.ExternalStorageEndToEndTests+InMemoryStorageDriver",
        new Dictionary<string, byte[]>
        {
            ["original-claim-key"] = new Payload
            {
                Data = ByteString.CopyFromUtf8("untouched"),
                Metadata = { ["encoding"] = ByteString.CopyFromUtf8("test/encoding") },
            }.ToByteArray(),
        });

    private static HistoryInMemoryStorage.EncodedSnapshot Example() => HistoryInMemoryStorage.Encode(new[] { Image() });

    private static string Write(HistoryInMemoryStorage.EncodedSnapshot snapshot)
    {
        var directory = Directory.CreateTempSubdirectory("history-storage-").FullName;
        foreach (var pair in snapshot.Files)
        {
            var path = Path.Combine(directory, pair.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, pair.Value);
        }
        return directory;
    }
}

namespace Temporalio.Tests.Extensions.Aws.S3Driver;

using System.Collections.Concurrent;
using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Temporalio.Extensions.Aws.S3Driver.AwsSdk;
using Xunit;

public class AwsSdkS3StorageDriverClientTests
{
    [Fact]
    public async Task ObjectExistsAsync_Returns200AsTrueAnd404AsFalse()
    {
        using var server = new FakeS3Server();
        using var amazonClient = server.NewAmazonS3Client();
        var client = new AwsSdkS3StorageDriverClient(amazonClient);
        Assert.True(await client.ObjectExistsAsync("my-bucket", "my-key", default));

        server.Status = HttpStatusCode.NotFound;
        Assert.False(await client.ObjectExistsAsync("my-bucket", "my-key", default));
    }

    [Fact]
    public async Task ObjectExistsAsync_ErrorOtherThan404_Throws()
    {
        using var server = new FakeS3Server { Status = HttpStatusCode.Forbidden };
        using var amazonClient = server.NewAmazonS3Client();
        var client = new AwsSdkS3StorageDriverClient(amazonClient);

        var err = await Assert.ThrowsAsync<AmazonS3Exception>(
            () => client.ObjectExistsAsync("my-bucket", "my-key", default));
        Assert.Equal(HttpStatusCode.Forbidden, err.StatusCode);
    }

    [Fact]
    public async Task PutObjectAsync_SendsDataToBucketAndKey()
    {
        using var server = new FakeS3Server();
        using var amazonClient = server.NewAmazonS3Client();
        var client = new AwsSdkS3StorageDriverClient(amazonClient);

        await client.PutObjectAsync("my-bucket", "my-key", new byte[] { 0, 1 }, default);

        var request = Assert.Single(server.Requests);
        Assert.Equal("PUT", request.Method);
        Assert.Equal("/my-bucket/my-key", request.Path);
        Assert.Equal(new byte[] { 0, 1 }, request.Body);
    }

    [Fact]
    public async Task GetObjectAsync_ReturnsTheResponseBody()
    {
        using var server = new FakeS3Server { Body = new byte[] { 0, 1 } };
        using var amazonClient = server.NewAmazonS3Client();
        var client = new AwsSdkS3StorageDriverClient(amazonClient);

        Assert.Equal(new byte[] { 0, 1 }, await client.GetObjectAsync("my-bucket", "my-key", default));
    }

    [Fact]
    public void Describe_ReturnsTheClientRegion()
    {
        using var amazonClient = new AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USWest2);
        var client = new AwsSdkS3StorageDriverClient(amazonClient);

        Assert.Equal(new Dictionary<string, string> { ["client_region"] = "us-west-2" }, client.Describe());
    }

    private sealed record RecordedRequest(string Method, string Path, byte[] Body);

    /// <summary>
    /// A fake S3 server that responds with the given status and body, recording requests. This is a
    /// real server because AWSSDK's .NET Framework build sends requests through HttpWebRequest, so
    /// it has no HttpClientFactory hook to stub responses with.
    /// </summary>
    private sealed class FakeS3Server : IDisposable
    {
        private readonly HttpListener listener;
        private readonly string url;

        public FakeS3Server()
        {
            // HttpListener can't bind port 0, so get a free port first. Something else may take it
            // before HttpListener binds it, so retry with another if that happens.
            for (var attempt = 1; ; attempt++)
            {
                url = $"http://localhost:{TestUtils.FreePort()}/";
                listener = new();
                listener.Prefixes.Add(url);
                try
                {
                    listener.Start();
                    break;
                }
                catch (HttpListenerException) when (attempt < 5)
                {
                    listener.Close();
                }
            }
            _ = Task.Run(LoopAsync);
        }

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public byte[] Body { get; set; } = Array.Empty<byte>();

        public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

        public AmazonS3Client NewAmazonS3Client() =>
            new(
                new AnonymousAWSCredentials(),
                new AmazonS3Config { ServiceURL = url, ForcePathStyle = true });

        public void Dispose() => listener.Close();

        private async Task LoopAsync()
        {
            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }
                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body);
                Requests.Enqueue(
                    new(context.Request.HttpMethod, context.Request.Url!.AbsolutePath, body.ToArray()));
                context.Response.StatusCode = (int)Status;
                context.Response.Close(Body, willBlock: true);
            }
        }
    }
}

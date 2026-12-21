using Occtoo.Onboarding.Sdk.Models;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;

namespace Occtoo.Onboarding.Sdk.Tests
{
    // No credentials and no network: the client is handed an HttpClient whose handler plays the part of
    // ingest, so these tests see exactly what the SDK puts on the wire for each step of an upload.
    public class UploadChunkTest
    {
        private const string Token = "token";
        private const string UploadId = "6ccfdcb4-2e87-5083-a455-90eac7f20e0c";
        private static readonly byte[] Content = Encoding.UTF8.GetBytes("not really a png");

        [Fact]
        public async Task ChunksAreSentAsUppercasePatch()
        {
            // .NET Framework sends the method exactly as written and Cloudflare rejects anything but
            // uppercase, so the spelling the SDK asks for is the spelling that has to be right.
            var ingest = new FakeIngest(patch: _ => Offset(Content.Length));
            using var client = ClientFor(ingest);

            var result = await client.UploadFileAsync(new MemoryStream(Content), Metadata(), Token);

            Assert.Equal(200, result.StatusCode);
            var chunk = Assert.Single(ingest.Requests, r => r.RequestUri!.AbsolutePath == $"/media/uploads/files/{UploadId}");
            Assert.Equal("PATCH", chunk.Method.Method);
        }

        [Fact]
        public async Task ARejectedChunkReturnsTheStatusAndBodyTheServerSent()
        {
            var ingest = new FakeIngest(patch: _ => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("<html><title>400 Bad Request</title>cloudflare</html>", Encoding.UTF8, "text/html")
            });
            using var client = ClientFor(ingest);

            var result = await client.UploadFileAsync(new MemoryStream(Content), Metadata(), Token);

            Assert.Equal(400, result.StatusCode);
            var error = Assert.Single(result.Errors);
            Assert.Contains("offset 0", error.Message);
            Assert.Contains("400 Bad Request", error.Message);
            Assert.Contains("cloudflare", error.Message);
        }

        [Fact]
        public async Task AChunkAnsweredWithoutAnOffsetIsReportedRatherThanThrown()
        {
            // This is the case that used to escape as "The given header was not found.".
            var ingest = new FakeIngest(patch: _ => new HttpResponseMessage(HttpStatusCode.NoContent));
            using var client = ClientFor(ingest);

            var result = await client.UploadFileAsync(new MemoryStream(Content), Metadata(), Token);

            Assert.Equal(500, result.StatusCode);
            Assert.Contains("Upload-Offset", Assert.Single(result.Errors).Message);
        }

        [Fact]
        public async Task TheSynchronousUploadReportsARejectedChunkTheSameWay()
        {
            var ingest = new FakeIngest(patch: _ => new HttpResponseMessage(HttpStatusCode.BadRequest));
            using var client = ClientFor(ingest);

            var result = client.UploadFile(new MemoryStream(Content), Metadata(), Token);

            Assert.Equal(400, result.StatusCode);
        }

        private static UploadMetadata Metadata()
        {
            return new UploadMetadata("file.png", "image/png", Content.Length, "unique-id");
        }

        private static HttpResponseMessage Offset(long offset)
        {
            var response = new HttpResponseMessage(HttpStatusCode.NoContent);
            response.Headers.Add("Upload-Offset", offset.ToString());
            return response;
        }

        // The public constructors draw from the SDK's shared pool, so the private one that takes an
        // HttpClient is the only way to put a fake handler underneath a client.
        private static OnboardingServiceClient ClientFor(HttpMessageHandler handler)
        {
            var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ingest.occtoo.com") };
            var constructor = typeof(OnboardingServiceClient).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new[] { typeof(string), typeof(string), typeof(HttpClient) },
                null)!;

            return (OnboardingServiceClient)constructor.Invoke(new object[] { "id", "secret", httpClient });
        }

        private sealed class FakeIngest : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> patch;

            public FakeIngest(Func<HttpRequestMessage, HttpResponseMessage> patch)
            {
                this.patch = patch;
            }

            public List<HttpRequestMessage> Requests { get; } = new List<HttpRequestMessage>();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                var path = request.RequestUri!.AbsolutePath;

                if (request.Method == HttpMethod.Post && path == "/media/uploads/files")
                {
                    var created = new HttpResponseMessage(HttpStatusCode.Created);
                    created.Headers.Location = new Uri($"/media/uploads/files/{UploadId}", UriKind.Relative);
                    return Task.FromResult(created);
                }

                if (path == $"/media/uploads/files/{UploadId}")
                {
                    return Task.FromResult(patch(request));
                }

                if (request.Method == HttpMethod.Get && path == $"/media/files/{UploadId}")
                {
                    var json = $"{{\"result\":{{\"id\":\"{UploadId}\",\"uniqueId\":\"unique-id\"}},\"errors\":[]}}";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }
    }
}

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Hako.Core.Instances;

namespace Hako.Tests;

[TestClass]
public sealed class PackClientTests
{
    [TestMethod]
    public async Task CodeRoundTripUsesOwnerOnlyForPublicationAndVerifiesDownload()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "pack");
            using var http = new HttpClient(new Handler()) { BaseAddress = new Uri("https://pack.test/") };
            var client = new PackClient(http);
            var progress = new Progress<double>();
            var id = await client.PublishAsync(path, "fixture", progress, default);
            Assert.AreEqual("abcd-efgh-2345", id);
            var info = await client.GetInfoAsync(" ABCDEFGH2345 ", default);
            var download = await client.DownloadAsync(id, info, progress, default);
            try { Assert.AreEqual("pack", File.ReadAllText(download)); }
            finally { File.Delete(download); }
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                client.DownloadAsync(id, info with { Sha256 = new string('0', 64) }, progress, default));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                client.DownloadAsync(id, info with { SizeBytes = 2 }, progress, default));
            Assert.ThrowsExactly<FormatException>(() => PackClient.Normalize("../archive"));
        }
        finally { File.Delete(path); }
    }

    private sealed class Handler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            const string route = "/v1/packs/shared";
            if (request.Method == HttpMethod.Post)
            {
                Assert.AreEqual(route, request.RequestUri!.AbsolutePath);
                Assert.AreEqual("Bearer fixture", request.Headers.Authorization?.ToString());
                Assert.AreEqual("application/zip", request.Content!.Headers.ContentType?.MediaType);
                Assert.AreEqual("pack", await request.Content.ReadAsStringAsync(token));
                return new HttpResponseMessage(HttpStatusCode.Created)
                    { Content = new StringContent("""{"code":"abcd-efgh-2345"}""") };
            }
            Assert.IsNull(request.Headers.Authorization);
            var json = JsonSerializer.Serialize(new { name = "Example", loader = "fabric", minecraft_version = "1.21",
                size_bytes = 4, sha256 = Convert.ToHexString(SHA256.HashData("pack"u8)) });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri!.AbsolutePath switch
            {
                route + "/abcd-efgh-2345" => json,
                route + "/abcd-efgh-2345/archive" => "pack",
                _ => throw new AssertFailedException()
            }) };
        }
    }
}

using Hako.Core;
using System.Net;
using System.Text.Json;

namespace Hako.Tests;

[TestClass]
public class CubicleTests
{
    private sealed class Api : HttpMessageHandler
    {
        internal readonly List<(string Path, string? Token)> Calls = [];
        internal bool RejectRefresh;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((path, request.Headers.TryGetValues("x-auth-token", out var values) ? values.Single() : null));
            if (RejectRefresh && path.EndsWith("/refresh")) return new(HttpStatusCode.BadRequest);
            if (path.EndsWith("/refresh"))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Assert.AreEqual("refresh-a", body.RootElement.GetProperty("refreshToken").GetString());
            }
            var json = path switch
            {
                "/v1/auth/login" => """{"challenge":{"kind":"AUTH_CHALLENGE_KIND_EMAIL_MISSING","pendingToken":"pending"}}""",
                "/v1/auth/email" => """{"resendAfterSeconds":60}""",
                "/v1/auth/email/confirm" => """{"auth":{"accessToken":{"value":"access-a","expiresAt":"2000-01-01T00:00:00Z"},"refreshToken":{"value":"refresh-a","expiresAt":"2099-01-01T00:00:00Z"}}}""",
                "/v1/auth/minecraft-session" => """{"username":"Player","uuid":"069a79f444e94726a5befca90e38aaf5"}""",
                "/v1/auth/refresh" => """{"accessToken":{"value":"access-b","expiresAt":"2099-01-01T00:00:00Z"},"refreshToken":{"value":"refresh-b","expiresAt":"2099-01-01T00:00:00Z"}}""",
                "/v1/auth/logout" => "{}",
                "/v1/servers" => """{"servers":[{"fullName":"Test","mcVersion":"1.21","domain":"example.org","port":25565}]}""",
                _ => throw new AssertFailedException(path)
            };
            return new() { Content = new StringContent(json) };
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChallengeSessionRefreshAndLogout(bool reject)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var api = new Api { RejectRefresh = reject };
            using var http = new HttpClient(api);
            var client = new CubicleClient(http, root.FullName);
            var challenge = await client.LoginAsync("Player", "fixture", default);
            Assert.IsNull(await client.ProfileAsync());
            Assert.AreEqual(60, await client.SendCodeAsync(challenge!.PendingToken, "test@example.org", default));
            await client.ConfirmAsync(challenge.PendingToken, "123456", default);
            Assert.AreEqual("pending", api.Calls[2].Token);
            Assert.AreEqual("access-a", api.Calls[3].Token);
            var restored = new CubicleClient(http, root.FullName);
            Assert.AreEqual(reject ? null : "Player", await restored.ProfileAsync());
            Assert.AreEqual("Test", (await restored.ServersAsync(default))!.Servers!.Single().FullName);
            Assert.IsNull(api.Calls.Last().Token);
            await restored.ProfileAsync(logout: true);
            if (!reject) Assert.AreEqual(("/v1/auth/logout", "access-b"), api.Calls.Last());
            Assert.IsNull(await client.ProfileAsync());
            Assert.AreEqual(0, root.GetFiles().Length);
        }
        finally { root.Delete(true); }
    }
}

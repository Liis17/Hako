using System.Security.Cryptography;
using System.Text;
using Cubicle.Proto.Catalog;
using Cubicle.Proto.Identity;
using Cubicle.Proto.Profiles;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Hako.Core;

namespace Hako.Tests;

[TestClass]
public class CubicleTests
{
    private sealed class Api : CallInvoker
    {
        internal bool RejectRefresh;
        internal int Refreshes;

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            object Reply()
            {
                if (request is RefreshTokenRequest refresh)
                {
                    Refreshes++;
                    Assert.AreEqual("refresh-a", refresh.RefreshToken);
                    if (RejectRefresh) throw new RpcException(new Status(StatusCode.Unauthenticated, "expired"));
                    return Session();
                }
                return request switch
                {
                    LoginRequest => new AuthResponse { Challenge = new AuthChallenge
                    {
                        Kind = AuthChallengeKind.EmailMissing, PendingToken = "pending"
                    } },
                    SetPendingEmailRequest => new SendEmailVerificationResponse { ResendAfterSeconds = 60 },
                    ConfirmEmailRequest => new ConfirmEmailResponse { Verified = true, Auth = Session() },
                    LogoutRequest => new LogoutResponse(),
                    Cubicle.Proto.Public.V1.Profiles.GetMyProfileRequest => new PlayerProfile
                    {
                        Header = new ProfileHeader { Username = "Player", Level = 8, AvatarUrl = "https://example.org/avatar" },
                        Playtime = new ProfilePlaytime { TotalMinutes = 125 }
                    },
                    _ when typeof(TResponse) == typeof(ServerList) => new ServerList { Servers = { new Server { FullName = "Test" } } },
                    _ => throw new AssertFailedException(method.FullName)
                };
            }

            Task<TResponse> result;
            try { result = Task.FromResult((TResponse)Reply()); }
            catch (RpcException ex) { result = Task.FromException<TResponse>(ex); }
            return new(result, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });
        }

        private static AuthResponse Session() => new()
        {
            AccessToken = new Token { Value = "access-b", ExpiresAt = Timestamp.FromDateTime(DateTime.UtcNow.AddHours(1)) },
            RefreshToken = new Token { Value = "refresh-b" }
        };

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw new NotSupportedException();
        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw new NotSupportedException();
        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
    }

    [TestMethod]
    public async Task ChallengeProfileAndLogoutUseSdkSession()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var api = new Api();
            await using (var client = new CubicleClient(root.FullName, "1.17.0", () => api))
            {
                Assert.AreEqual("Test", (await client.ServersAsync(default)).Single().FullName);
                var challenge = await client.LoginAsync("Player", "fixture", default);
                Assert.IsTrue(challenge!.IsEmailMissing);
                Assert.IsNull(await client.ProfileAsync());
                var sent = await client.SendCodeAsync("test@example.org", default);
                Assert.AreEqual(TimeSpan.FromMinutes(1), sent.ResendAfter);
                await client.ConfirmAsync("123456", default);
            }
            await using var restored = new CubicleClient(root.FullName, "1.17.0", () => api);
            var profile = await restored.ProfileAsync();
            Assert.AreEqual("Player", profile!.Header.Username);
            Assert.AreEqual(8, profile.Header.Level);
            Assert.AreEqual(125L, profile.Playtime.TotalMinutes);
            await restored.ProfileAsync(logout: true);
            Assert.IsNull(await restored.ProfileAsync());
            Assert.AreEqual(0, root.GetFiles().Length);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MigratesLegacyDeviceAndRotatesOrClearsTokens(bool reject)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string legacy = """
                {"accessToken":{"value":"access-a","expiresAt":"2000-01-01T00:00:00Z"},
                 "refreshToken":{"value":"refresh-a","expiresAt":"2099-01-01T00:00:00Z"},
                 "username":"Player","uuid":"069a79f444e94726a5befca90e38aaf5","device":"original-device"}
                """;
            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(legacy), "Hako.Cubicle.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
            await File.WriteAllBytesAsync(Path.Combine(root.FullName, "cubicle-session.dat"), encrypted);
            var api = new Api { RejectRefresh = reject };
            await using var client = new CubicleClient(root.FullName, "1.17.0", () => api);
            Assert.AreEqual(reject ? null : "Player", (await client.ProfileAsync())?.Header.Username);
            Assert.AreEqual(1, api.Refreshes);
            var store = new CubicleTokenStore(root.FullName);
            await store.OpenAsync();
            Assert.AreEqual(reject ? null : "refresh-b", (await store.LoadAsync())?.RefreshToken);
            if (!reject) Assert.AreEqual("original-device", store.Device);
        }
        finally { root.Delete(true); }
    }
}

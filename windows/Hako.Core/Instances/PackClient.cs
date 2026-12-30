using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hako.Core.Instances;

public sealed record PackInfo(string Name, string Loader,
    [property: JsonPropertyName("minecraft_version")] string MinecraftVersion,
    [property: JsonPropertyName("size_bytes")] long SizeBytes, string Sha256);
internal sealed record PackReceipt(string Code);

public sealed class PackClient
{
    private static readonly HttpClient Service = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = HakoAuthApiClient.ServiceBaseAddress,
        MaxResponseContentBufferSize = 64 * 1024,
        Timeout = TimeSpan.FromHours(1)
    };
    private const string Route = "v1/packs/shared";
    private readonly HttpClient _client;
    public PackClient() : this(Service) { }
    internal PackClient(HttpClient client) => _client = client;

    public static string Normalize(string input)
    {
        var id = input.Trim().Replace("-", "").ToLowerInvariant();
        if (id.Length != 12 || !id.All(char.IsAsciiLetterOrDigit)) throw new FormatException();
        return $"{id[..4]}-{id[4..8]}-{id[8..]}";
    }

    public async Task<string> PublishAsync(string path, string session, IProgress<double> progress, CancellationToken token)
    {
        using var source = File.OpenRead(path);
        using var request = new HttpRequestMessage(HttpMethod.Post, Route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
        request.Content = new Upload(source, progress);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        using var response = await _client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var receipt = JsonSerializer.Deserialize(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false),
            HakoJsonContext.Default.PackReceipt);
        return Normalize(receipt?.Code ?? throw new InvalidDataException());
    }

    public async Task<PackInfo> GetInfoAsync(string id, CancellationToken token)
    {
        using var response = await _client.GetAsync($"{Route}/{Normalize(id)}", token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var info = JsonSerializer.Deserialize(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false),
            HakoJsonContext.Default.PackInfo);
        return info is { SizeBytes: > 0 and <= SharedPack.MaxSize, Sha256.Length: 64 } ? info : throw new InvalidDataException();
    }

    public async Task<string> DownloadAsync(string id, PackInfo info, IProgress<double> progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromHours(1));
        using var response = await _client.GetAsync($"{Route}/{Normalize(id)}/archive",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".hakopack");
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            await TransferAsync(source, file, info.SizeBytes, progress, timeout.Token).ConfigureAwait(false);
            file.Position = 0;
            var sha = await SHA256.HashDataAsync(file, timeout.Token).ConfigureAwait(false);
            if (!Convert.ToHexString(sha).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            return path;
        }
        catch { File.Delete(path); throw; }
    }

    private static async Task TransferAsync(Stream input, Stream output, long length,
        IProgress<double> progress, CancellationToken token)
    {
        var buffer = new byte[81920];
        long done = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if ((done += read) > length) throw new InvalidDataException();
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            progress.Report((double)done / length);
        }
        if (done != length) throw new InvalidDataException();
    }

    private sealed class Upload(Stream input, IProgress<double> progress) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = input.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token) =>
            TransferAsync(input, stream, input.Length, progress, token);
    }
}

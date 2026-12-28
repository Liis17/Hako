using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hako.Core.Instances;

internal sealed class LaunchArgumentSourceJsonConverter : JsonStringEnumConverter<LaunchArgumentSource>
{
    public LaunchArgumentSourceJsonConverter() : base(JsonNamingPolicy.CamelCase) { }
}

internal sealed class InstanceInstallationStateJsonConverter : JsonStringEnumConverter<InstanceInstallationState>
{
    public InstanceInstallationStateJsonConverter() : base(JsonNamingPolicy.CamelCase) { }
}

internal sealed class InstanceModLoaderJsonConverter : JsonConverter<InstanceModLoader>
{
    public override InstanceModLoader Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        ModLoaders.Parse(reader.GetString()?.ToLowerInvariant() ?? "") ?? throw new JsonException("Unknown loader.");

    public override void Write(Utf8JsonWriter writer, InstanceModLoader value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Id());
}

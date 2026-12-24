using System.Text.Json.Serialization;

namespace EntityWarden;

[JsonConverter(typeof(JsonStringEnumConverter<IdentityGenerationStrategy>))]
internal enum IdentityGenerationStrategy
{
    ByDefault = 0,
    Always = 1
}

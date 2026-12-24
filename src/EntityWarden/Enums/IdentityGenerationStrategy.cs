using System.Text.Json.Serialization;

namespace EntityWarden.Enums;

[JsonConverter(typeof(JsonStringEnumConverter<IdentityGenerationStrategy>))]
internal enum IdentityGenerationStrategy
{
    ByDefault = 0,
    Always = 1
}

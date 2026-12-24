using EntityWarden.Abstractions;
using EntityWarden.Attributes;

namespace WebApiExample.Persistence;

[EntityRegistry]
public sealed partial class AppEntityRegistry : IEntityRegistry;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Attributes;

namespace WebApiExample.Persistence;

[EntityRegistry]
public sealed partial class AppEntityRegistry : IEntityRegistry;
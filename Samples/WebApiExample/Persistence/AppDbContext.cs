using Microsoft.EntityFrameworkCore;
using SharpPersistence.Migrator.EfCore.Attributes;

namespace WebApiExample.Persistence;

[BindEntityRegistry<AppEntityRegistry>]
public sealed partial class AppDbContext : DbContext;

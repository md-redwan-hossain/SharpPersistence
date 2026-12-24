using Microsoft.EntityFrameworkCore;
using EntityWarden.EfCore.Attributes;

namespace WebApiExample.Persistence;

[BindEntityRegistry<AppEntityRegistry>]
public sealed partial class AppDbContext : DbContext;

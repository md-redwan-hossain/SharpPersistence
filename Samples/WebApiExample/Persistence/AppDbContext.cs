using Microsoft.EntityFrameworkCore;
using EntityWarden.EfCore;

namespace WebApiExample.Persistence;

[BindEntityRegistry<AppEntityRegistry>]
public sealed partial class AppDbContext : DbContext;

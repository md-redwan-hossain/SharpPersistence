using SharpPersistence.Abstractions.Attributes;

namespace WebApiExample.Entities;

[Entity]
public sealed class Category
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<Product> Products { get; set; } = [];
}

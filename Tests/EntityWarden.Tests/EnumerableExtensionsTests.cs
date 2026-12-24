using EntityWarden.Extensions;
using Shouldly;

namespace EntityWarden.Tests;

public class EnumerableExtensionsTests
{
    [Fact]
    public void CursorPaginate()
    {
        var data = Enumerable.Range(1, 100).OrderBy(x => x).EnumerableOffsetPaginate(1, 10);
        data.ShouldNotBeEmpty();
    }
}
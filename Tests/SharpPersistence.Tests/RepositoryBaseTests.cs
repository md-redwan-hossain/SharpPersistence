using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Microsoft.Extensions.DependencyInjection;
using SharpPersistence.Abstractions;
using SharpPersistence.Tests.TestDependencyFiles;

namespace SharpPersistence.Tests;

#pragma warning disable CS0618
public class RepositoryBaseTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection;
    private readonly TestDbContext _dbContext;
    private readonly ITestRepository _repository;
    private readonly ServiceProvider _serviceProvider;

    public RepositoryBaseTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();

        services.AddDbContext<TestDbContext>(options => options.UseSqlite(_connection));
        services.AddScoped<ITestRepository, TestRepository>();

        _serviceProvider = services.BuildServiceProvider();
        _dbContext = _serviceProvider.GetRequiredService<TestDbContext>();
        _repository = _serviceProvider.GetRequiredService<ITestRepository>();

        _dbContext.Database.EnsureCreated();
    }

    public async ValueTask InitializeAsync()
    {
        await _repository.RemoveManyDirectAsync(x => x.Id > int.MinValue);

        var seed = new List<TestEntity>
        {
            new() { Name = "A", NumericValue = 1 },
            new() { Name = "B", NumericValue = 2 },
            new() { Name = "C", NumericValue = 3 },
            new() { Name = "D", NumericValue = 4 },
        };

        await _repository.CreateManyAsync(seed);

        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        _dbContext.Dispose();
        _connection.Dispose();
        _serviceProvider.Dispose();

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task CreateAsync_AddsEntity()
    {
        var entity = new TestEntity { Name = "E", NumericValue = 5 };

        await _repository.CreateAsync(entity, TestContext.Current.CancellationToken);

        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        _dbContext.TestEntities.Count().ShouldBe(5);
    }

    [Fact]
    public async Task CreateManyAsync_AddsEntities()
    {
        var entities = new[]
            { new TestEntity { Name = "F", NumericValue = 6 }, new TestEntity { Name = "G", NumericValue = 7 } };

        await _repository.CreateManyAsync(entities, TestContext.Current.CancellationToken);

        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        _dbContext.TestEntities.Count().ShouldBe(6);
    }

    [Fact]
    public async Task GetOneAsync_ReturnsCorrectEntity()
    {
        var entity = await _repository.GetOneAsync(e => e.Name == "A", TestContext.Current.CancellationToken);

        entity.ShouldNotBeNull();
        entity.NumericValue.ShouldBe(1);
    }

    [Fact]
    public async Task GetOneAsync_WithTracking()
    {
        var entity = await _repository.GetOneAsync(e => e.Name == "A", true, TestContext.Current.CancellationToken);
        entity.ShouldNotBeNull();
        _dbContext.Entry(entity).State.ShouldBe(EntityState.Unchanged);
    }

    [Fact]
    public async Task GetOneSubsetAsync_ReturnsProjection()
    {
        var value = await _repository.GetOneSubsetAsync(
            condition: e => e.Name == "A",
            subsetSelector: e => e.NumericValue,
            cancellationToken: TestContext.Current.CancellationToken);

        value.ShouldBe(1);
    }

    [Fact]
    public async Task GetAllSortedAndPaginatedSubsetAsync_ReturnsCorrectPage()
    {
        var result = await _repository.GetAllSortedAndPaginatedSubsetAsync<string, int>
            (1, 2, e => e.Name, (e => e.NumericValue, false), TestContext.Current.CancellationToken);

        result.Count.ShouldBe(2);
        result.First().ShouldBe("A");
    }

    [Fact]
    public async Task GetAllSortedAndPaginatedSubsetAsync_WithConditionAndTracking()
    {
        var result = await _repository.GetAllSortedAndPaginatedSubsetAsync<string, int>(
            page: 1, limit: 2,
            condition: e => e.NumericValue > 1,
            subsetSelector: e => e.Name,
            sorter: (e => e.NumericValue, false),
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);

        result.Count.ShouldBe(2);
        result.ShouldContain("B");
    }

    [Fact]
    public async Task GetAllSortedAndPaginatedAsync_ReturnsCorrectPage()
    {
        var result = await _repository.GetAllSortedAndPaginatedAsync(1, 2, (e => e.NumericValue, false),
            TestContext.Current.CancellationToken);

        result.Count.ShouldBe(2);
        result.First().Name.ShouldBe("A");
    }

    [Fact]
    public async Task GetAllSortedAndPaginatedAsync_WithConditionAndTracking()
    {
        var result = await _repository.GetAllSortedAndPaginatedAsync(
            page: 1,
            limit: 2,
            condition: e => e.NumericValue > 1,
            sorter: (e => e.NumericValue, false),
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);

        result.Count.ShouldBe(2);
        result.All(e => e.NumericValue > 1).ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSortedSubsetAsync_ReturnsSortedSubset()
    {
        var result = await _repository.GetAllSortedSubsetAsync<string, int>(e => e.Name, (e => e.NumericValue, true),
            TestContext.Current.CancellationToken);

        result.Count.ShouldBe(4);
        result.First().ShouldBe("D");
    }

    [Fact]
    public async Task GetAllSortedSubsetAsync_WithConditionAndTracking()
    {
        var result = await _repository.GetAllSortedSubsetAsync<string, int>(
            condition: e => e.NumericValue > 2,
            subsetSelector: e => e.Name,
            sorter: (e => e.NumericValue, false),
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);

        result.Count.ShouldBe(2);
        result.ShouldContain("C");
    }

    [Fact]
    public async Task GetAllSortedAsync_ReturnsSorted()
    {
        var result =
            await _repository.GetAllSortedAsync((e => e.NumericValue, true), TestContext.Current.CancellationToken);

        result.Count.ShouldBe(4);
        result.First().Name.ShouldBe("D");
    }

    [Fact]
    public async Task GetAllSortedAsync_WithConditionAndTracking()
    {
        var result = await _repository.GetAllSortedAsync(
            condition: e => e.NumericValue > 2,
            sorter: (e => e.NumericValue, false),
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);

        result.Count.ShouldBe(2);
        result.All(e => e.NumericValue > 2).ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSubsetAsync_ReturnsSubset()
    {
        var result = await _repository.GetAllSubsetAsync(e => e.Name, TestContext.Current.CancellationToken);

        result.Count.ShouldBe(4);
        result.ShouldContain("A");
    }

    [Fact]
    public async Task GetAllSubsetAsync_WithConditionAndTracking()
    {
        var result = await _repository.GetAllSubsetAsync(
            condition: e => e.NumericValue > 2,
            subsetSelector: e => e.Name,
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);

        result.Count.ShouldBe(2);
        result.ShouldContain("C");
    }

    [Fact]
    public async Task GetAllAsync_ReturnsAll()
    {
        var result = await _repository.GetAllAsync(TestContext.Current.CancellationToken);

        result.Count.ShouldBe(4);
    }

    [Fact]
    public async Task GetAllAsync_WithConditionAndTracking()
    {
        var result =
            await _repository.GetAllAsync(e => e.NumericValue > 2, true, TestContext.Current.CancellationToken);

        result.Count.ShouldBe(2);
        result.All(e => e.NumericValue > 2).ShouldBeTrue();
    }

    [Fact]
    public async Task ExistsAsync_ReturnsTrueIfExists()
    {
        var exists = await _repository.ExistsAsync(e => e.Name == "A", TestContext.Current.CancellationToken);

        exists.ShouldBeTrue();
    }

    [Fact]
    public async Task EveryAsync_ReturnsTrueIfAllMatch()
    {
        var all = await _repository.EveryAsync(e => e.NumericValue > 0, TestContext.Current.CancellationToken);

        all.ShouldBeTrue();
    }

    [Fact]
    public async Task EveryAsync_WithFilter_ReturnsTrueIfAllMatch()
    {
        var all = await _repository.EveryAsync(x => x.Name == "A" || x.Name == "B", e => e.NumericValue > 0,
            TestContext.Current.CancellationToken);

        all.ShouldBeTrue();
    }

    [Fact]
    public async Task ExistsAsync_WithFilter_ReturnsTrueIfNoneMatch()
    {
        var all = await _repository.ExistsAsync(x => x.Name == "A" || x.Name == "B", e => e.NumericValue > 11222,
            TestContext.Current.CancellationToken);

        all.ShouldBeFalse();
    }

    [Fact]
    public async Task GetCountAsync_ReturnsCount()
    {
        var count = await _repository.GetCountAsync(TestContext.Current.CancellationToken);

        count.ShouldBe(4);
    }

    [Fact]
    public async Task GetCountAsync_WithCondition()
    {
        var count = await _repository.GetCountAsync(e => e.NumericValue > 2, TestContext.Current.CancellationToken);

        count.ShouldBe(2);
    }

    [Fact]
    public async Task Remove_RemovesEntity()
    {
        _dbContext.ChangeTracker.Clear();

        var entity = await _repository.GetOneAsync(e => e.Name == "A", TestContext.Current.CancellationToken);

        entity.ShouldNotBeNull();

        _repository.Remove(entity);

        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        (await _repository.ExistsAsync(e => e.Name == "A", TestContext.Current.CancellationToken)).ShouldBeFalse();
    }

    [Fact]
    public async Task RemoveMany_RemovesEntities()
    {
        _dbContext.ChangeTracker.Clear();

        var entities = (await _repository.GetAllAsync(e => e.NumericValue > 2, TestContext.Current.CancellationToken))
            .ToList();

        _repository.RemoveMany(entities);

        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        (await _repository.GetCountAsync(TestContext.Current.CancellationToken)).ShouldBe(2);
    }

    [Fact]
    public async Task RemoveManyDirectAsync_RemovesEntities()
    {
        _dbContext.ChangeTracker.Clear();

        var removed = await _repository.RemoveManyDirectAsync(
            e => e.NumericValue > 2,
            TestContext.Current.CancellationToken);

        removed.ShouldBe(2);

        (await _repository.GetCountAsync(TestContext.Current.CancellationToken)).ShouldBe(2);
    }

    [Fact]
    public async Task Update_UpdatesEntity()
    {
        _dbContext.ChangeTracker.Clear();

        var entity = await _repository.GetOneAsync(e => e.Name == "A", TestContext.Current.CancellationToken);

        entity.ShouldNotBeNull();

        entity.NumericValue = 100;

        _repository.Update(entity);

        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        (await _repository.GetOneAsync(e => e.Name == "A", TestContext.Current.CancellationToken))?.NumericValue
            .ShouldBe(100);
    }

    [Fact]
    public async Task UpdateMany_UpdatesEntities()
    {
        _dbContext.ChangeTracker.Clear();

        var entities = (await _repository.GetAllAsync(e => e.NumericValue > 2, TestContext.Current.CancellationToken))
            .ToList();

        foreach (var e in entities) e.NumericValue += 10;

        _repository.UpdateMany(entities);

        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        (await _repository.GetOneAsync(e => e.Name == "C", TestContext.Current.CancellationToken))?.NumericValue
            .ShouldBe(13);
    }

    [Fact]
    public void TrackEntity_AttachesEntity()
    {
        var entity = new TestEntity { Id = 999, Name = "Z", NumericValue = 99 };

        _repository.TrackEntity(entity);

        _dbContext.Entry(entity).State.ShouldBe(EntityState.Unchanged);
    }

    [Fact]
    public async Task GetOneAsync_WithCancellationToken()
    {
        var entity = await _repository.GetOneAsync(e => e.Name == "A", TestContext.Current.CancellationToken);

        entity.ShouldNotBeNull();
    }

    [Fact]
    public async Task GetOneAsync_WithEnableTracking()
    {
        var entity = await _repository.GetOneAsync(e => e.Name == "A", true, TestContext.Current.CancellationToken);

        entity.ShouldNotBeNull();
    }

    [Fact]
    public async Task GetOneSubsetAsync_AllParams()
    {
        var value = await _repository.GetOneSubsetAsync(
            condition: e => e.Name == "A",
            subsetSelector: e => e.NumericValue,
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);

        value.ShouldBe(1);
    }

    [Fact]
    public async Task GetOneSubsetAsync_WithCancellationToken()
    {
        var value = await _repository.GetOneSubsetAsync(
            condition: e => e.Name == "A",
            subsetSelector: e => e.NumericValue,
            cancellationToken: TestContext.Current.CancellationToken);

        value.ShouldBe(1);
    }

    [Fact]
    public async Task GetAllSortedAndPaginatedSubsetAsync_Basic()
    {
        var entity = await _repository.GetAllSortedAndPaginatedSubsetAsync<string, int>(1, 2, e => e.Name,
            (e => e.NumericValue, false), TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(2);
    }


    [Fact]
    public async Task GetAllSortedAndPaginatedSubsetAsync_WithCondition()
    {
        var entity = await _repository.GetAllSortedAndPaginatedSubsetAsync<string, int>(
            page: 1,
            limit: 2,
            condition: e => e.NumericValue > 1,
            subsetSelector: e => e.Name,
            sorter: (e => e.NumericValue, false),
            cancellationToken: TestContext.Current.CancellationToken);

        entity.All(x => x != "A").ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSortedAndPaginatedSubsetAsync_WithEnableTracking()
    {
        var entity = await _repository.GetAllSortedAndPaginatedSubsetAsync<string, int>(1, 2, e => e.Name,
            (e => e.NumericValue, false), true, TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(2);
    }

    [Fact]
    public async Task GetAllSortedAndPaginatedSubsetAsync_WithConditionAndEnableTracking()
    {
        var entity = await _repository.GetAllSortedAndPaginatedSubsetAsync<string, int>(
            page: 1,
            limit: 2,
            condition: e => e.NumericValue > 1,
            subsetSelector: e => e.Name,
            sorter: (e => e.NumericValue, false),
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);

        entity.All(x => x != "A").ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSortedAndPaginatedAsync_Basic()
    {
        var entity = await _repository.GetAllSortedAndPaginatedAsync(1, 2, (e => e.NumericValue, false),
            TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(2);
    }

    [Fact]
    public async Task GetAllSortedAndPaginatedAsync_WithCondition()
    {
        var entity = await _repository.GetAllSortedAndPaginatedAsync(
            page: 1,
            limit: 2,
            condition: e => e.NumericValue > 1,
            sorter: (e => e.NumericValue, false),
            cancellationToken: TestContext.Current.CancellationToken);

        entity.All(x => x.NumericValue > 1).ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSortedAndPaginatedAsync_WithEnableTracking()
    {
        var entity = await _repository.GetAllSortedAndPaginatedAsync(1, 2, (e => e.NumericValue, false), true,
            TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(2);
    }

    [Fact]
    public async Task GetAllSortedAndPaginatedAsync_WithConditionAndEnableTracking()
    {
        var entity = await _repository.GetAllSortedAndPaginatedAsync(
            page: 1,
            limit: 2,
            condition: e => e.NumericValue > 1,
            sorter: (e => e.NumericValue, false),
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);

        entity.All(x => x.NumericValue > 1).ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSortedSubsetAsync_Basic()
    {
        var entity = await _repository.GetAllSortedSubsetAsync<string, int>(e => e.Name, (e => e.NumericValue, false),
            TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(4);
    }

    [Fact]
    public async Task GetAllSortedSubsetAsync_WithCondition()
    {
        var entity = await _repository.GetAllSortedSubsetAsync<string, int>(
            condition: e => e.NumericValue > 1,
            subsetSelector: e => e.Name,
            sorter: (e => e.NumericValue, false),
            cancellationToken: TestContext.Current.CancellationToken);

        entity.All(x => x != "A").ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSortedSubsetAsync_WithEnableTracking()
    {
        var entity = await _repository.GetAllSortedSubsetAsync<string, int>(e => e.Name, (e => e.NumericValue, false),
            true,
            TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(4);
    }

    [Fact]
    public async Task GetAllSortedSubsetAsync_WithConditionAndEnableTracking()
    {
        var entity = await _repository.GetAllSortedSubsetAsync<string, int>(
            condition: e => e.NumericValue > 1,
            subsetSelector: e => e.Name,
            sorter: (e => e.NumericValue, false),
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);

        entity.All(x => x != "A").ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSortedAsync_WithConditionAndEnableTracking()
    {
        var entity = await _repository.GetAllSortedAsync(
            condition: e => e.NumericValue > 1,
            sorter: (e => e.NumericValue, false),
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);

        entity.All(x => x.NumericValue > 1).ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSortedAsync_WithCondition()
    {
        var entity = await _repository.GetAllSortedAsync(
            condition: e => e.NumericValue > 1,
            sorter: (e => e.NumericValue, false),
            cancellationToken: TestContext.Current.CancellationToken);

        entity.All(x => x.NumericValue > 1).ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSortedAsync_WithEnableTracking()
    {
        var entity = await _repository
            .GetAllSortedAsync((e => e.NumericValue, false), true, TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(4);
    }

    [Fact]
    public async Task GetAllSortedAsync_Basic()
    {
        var entity =
            await _repository.GetAllSortedAsync((e => e.NumericValue, false), TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(4);
    }

    [Fact]
    public async Task GetAllSubsetAsync_WithConditionAndEnableTracking()
    {
        var entity = await _repository.GetAllSubsetAsync(
            condition: e => e.NumericValue > 1,
            subsetSelector: e => e.Name,
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);

        entity.All(x => x != "A").ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSubsetAsync_WithCondition()
    {
        var entity = await _repository.GetAllSubsetAsync(
            condition: e => e.NumericValue > 1,
            subsetSelector: e => e.Name,
            cancellationToken: TestContext.Current.CancellationToken);

        entity.All(x => x != "A").ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllSubsetAsync_WithEnableTracking()
    {
        var entity = await _repository.GetAllSubsetAsync(e => e.Name, true, TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(4);
    }

    [Fact]
    public async Task GetAllSubsetAsync_Basic()
    {
        var entity = await _repository.GetAllSubsetAsync(e => e.Name, TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(4);
    }

    [Fact]
    public async Task GetAllAsync_WithConditionAndEnableTracking()
    {
        var entity =
            await _repository.GetAllAsync(e => e.NumericValue > 1, true, TestContext.Current.CancellationToken);

        entity.All(x => x.NumericValue > 1).ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllAsync_WithCondition()
    {
        var entity = await _repository.GetAllAsync(e => e.NumericValue > 1, TestContext.Current.CancellationToken);

        entity.All(x => x.NumericValue > 1).ShouldBeTrue();
    }

    [Fact]
    public async Task GetAllAsync_WithEnableTracking()
    {
        var entity = await _repository.GetAllAsync(true, TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(4);
    }

    [Fact]
    public async Task GetAllAsync_Basic()
    {
        var entity = await _repository.GetAllAsync(TestContext.Current.CancellationToken);

        entity.Count.ShouldBe(4);
    }

    [Fact]
    public async Task GetOneSortedAsync_WithEnableTracking()
    {
        // Get the last entity by NumericValue descending, with enableTracking
        var entity = await _repository.GetOneSortedAsync(e => e.NumericValue > 0, (e => e.NumericValue, true), true,
            TestContext.Current.CancellationToken);

        entity.ShouldNotBeNull();
        entity.Name.ShouldBe("D");
        _dbContext.Entry(entity).State.ShouldBe(EntityState.Unchanged);
    }

    [Fact]
    public async Task GetOneSortedAsync_Basic()
    {
        // Get the last entity by NumericValue descending, without enableTracking param
        var entity = await _repository.GetOneSortedAsync(e => e.NumericValue > 0, (e => e.NumericValue, true),
            TestContext.Current.CancellationToken);

        entity.ShouldNotBeNull();
        entity.Name.ShouldBe("D");
    }

    [Fact]
    public async Task GetOneSortedSubsetAsync_WithEnableTracking_ReturnsProjectedValue()
    {
        // Should return the highest NumericValue (4) with tracking enabled
        var value = await _repository.GetOneSortedSubsetAsync(
            condition: e => e.NumericValue > 0,
            subsetSelector: e => e.NumericValue,
            sorter: (e => e.NumericValue, true),
            enableTracking: true,
            cancellationToken: TestContext.Current.CancellationToken);
        value.ShouldBe(4);
    }

    [Fact]
    public async Task GetOneSortedSubsetAsync_Basic_ReturnsProjectedValue()
    {
        // Should return the highest NumericValue (4) with default tracking (AsNoTracking)
        var value = await _repository.GetOneSortedSubsetAsync(
            condition: e => e.NumericValue > 0,
            subsetSelector: e => e.NumericValue,
            sorter: (e => e.NumericValue, true),
            cancellationToken: TestContext.Current.CancellationToken);
        value.ShouldBe(4);
    }

    [Fact]
    public async Task Query_Where_FirstOrDefaultAsync_ReturnsEntity()
    {
        var entity = await _repository.Query()
            .Where(e => e.Name == "A")
            .GetFirstOrDefaultAsync(TestContext.Current.CancellationToken);

        entity.ShouldNotBeNull();
        entity.NumericValue.ShouldBe(1);
        _dbContext.Entry(entity).State.ShouldBe(EntityState.Detached);
    }

    [Fact]
    public async Task Query_AsTracking_TracksEntity()
    {
        var entity = await _repository.Query()
            .Where(e => e.Name == "A")
            .EnableTracking()
            .GetFirstOrDefaultAsync(TestContext.Current.CancellationToken);

        entity.ShouldNotBeNull();
        _dbContext.Entry(entity).State.ShouldBe(EntityState.Unchanged);
    }

    [Fact]
    public async Task Query_ChainedOrderBy_AppliesThenBy()
    {
        var entities = await _repository.Query()
            .OrderBy(e => e.NumericValue)
            .OrderBy(e => e.Name)
            .GetAllAsync(TestContext.Current.CancellationToken);

        entities.Count.ShouldBe(4);
        entities.Select(e => e.Name).ShouldBe(["A", "B", "C", "D"]);
    }

    [Fact]
    public async Task Query_OrderByDesc_Page_ReturnsPage()
    {
        var entities = await _repository.Query()
            .OrderByDesc(e => e.NumericValue)
            .OffsetPaginate(1, 2)
            .GetAllAsync(TestContext.Current.CancellationToken);

        entities.Count.ShouldBe(2);
        entities.ElementAt(0).Name.ShouldBe("D");
        entities.ElementAt(1).Name.ShouldBe("C");
    }

    [Fact]
    public async Task Query_Select_Page_ReturnsProjection()
    {
        var names = await _repository.Query()
            .Where(e => e.NumericValue > 1)
            .OrderBy(e => e.Name)
            .OffsetPaginate(1, 2)
            .Select(e => e.Name)
            .GetAllAsync(TestContext.Current.CancellationToken);

        names.Count.ShouldBe(2);
        names.ShouldBe(["B", "C"]);
    }

    [Fact]
    public async Task Query_Select_ValueType_ReturnsProjection()
    {
        var values = await _repository.Query()
            .OrderBy(e => e.NumericValue)
            .Select(e => e.NumericValue)
            .GetAllAsync(TestContext.Current.CancellationToken);

        values.Count.ShouldBe(4);
        values.ShouldBe([1, 2, 3, 4]);
    }

    [Fact]
    public async Task Query_Select_ThenWhere_FiltersProjection()
    {
        var names = await _repository.Query()
            .Select(e => e.Name)
            .Where(n => n == "A" || n == "C")
            .OrderBy(n => n)
            .GetAllAsync(TestContext.Current.CancellationToken);

        names.ShouldBe(["A", "C"]);
    }

    [Fact]
    public async Task Query_CountAsync_WithWhere()
    {
        var count = await _repository.Query()
            .Where(e => e.NumericValue > 2)
            .GetCountAsync(TestContext.Current.CancellationToken);

        count.ShouldBe(2);
    }

    [Fact]
    public async Task Query_AnyAsync_WithPredicate()
    {
        var exists = await _repository.Query()
            .ExistsAsync(e => e.Name == "A", TestContext.Current.CancellationToken);

        exists.ShouldBeTrue();
    }

    [Fact]
    public async Task Query_AllAsync_ReturnsExpected()
    {
        var allPositive = await _repository.Query()
            .EveryAsync(e => e.NumericValue > 0, TestContext.Current.CancellationToken);

        allPositive.ShouldBeTrue();
    }

    [Fact]
    public async Task Query_OffsetPaginate_ClampsNonPositiveValues()
    {
        var entities = await _repository.Query()
            .OrderBy(e => e.NumericValue)
            .OffsetPaginate(0, 0)
            .GetAllAsync(TestContext.Current.CancellationToken);

        entities.Count.ShouldBe(1);
        entities.ElementAt(0).Name.ShouldBe("A");
    }

    [Fact]
    public async Task Query_IgnoreQueryFilters_IncludesSoftDeleted()
    {
        var deleted = await _repository.Query()
            .Where(e => e.Name == "A")
            .EnableTracking()
            .GetFirstOrDefaultAsync(TestContext.Current.CancellationToken);

        deleted.ShouldNotBeNull();
        deleted.IsDeleted = true;
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        _dbContext.ChangeTracker.Clear();

        var withoutIgnore = await _repository.Query()
            .GetAllAsync(TestContext.Current.CancellationToken);
        withoutIgnore.Count.ShouldBe(3);
        withoutIgnore.Any(e => e.Name == "A").ShouldBeFalse();

        var withIgnore = await _repository.Query()
            .IgnoreQueryFilters([TestDbContext.SoftDeleteFilter])
            .GetAllAsync(TestContext.Current.CancellationToken);
        withIgnore.Count.ShouldBe(4);
        withIgnore.Any(e => e is { Name: "A", IsDeleted: true }).ShouldBeTrue();
    }

    [Fact]
    public async Task Query_IgnoreQueryFilters_Parameterless_IncludesSoftDeleted()
    {
        var deleted = await _repository.Query()
            .Where(e => e.Name == "A")
            .EnableTracking()
            .GetFirstOrDefaultAsync(TestContext.Current.CancellationToken);

        deleted.ShouldNotBeNull();
        deleted.IsDeleted = true;
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        _dbContext.ChangeTracker.Clear();

        var withIgnore = await _repository.Query()
            .IgnoreQueryFilters()
            .GetAllAsync(TestContext.Current.CancellationToken);
        withIgnore.Count.ShouldBe(4);
        withIgnore.Any(e => e is { Name: "A", IsDeleted: true }).ShouldBeTrue();
    }

    [Fact]
    public async Task Query_SumAsync_DirectAndComputed_ReturnExpectedTotals()
    {
        var ct = TestContext.Current.CancellationToken;

        long directSum = await _repository.Query()
            .Where(e => e.NumericValue >= 2)
            .SumAsync(e => e.NumericValue, ct);

        long computedSum = await _repository.Query()
            .Where(e => e.NumericValue >= 2)
            .SumAsync(e => e.NumericValue * 2, ct);

        directSum.ShouldBeGreaterThan(0);
        computedSum.ShouldBe(directSum * 2);
    }

    [Fact]
    public async Task Query_MinOrNullAsync_And_MaxOrNullAsync_HandleEmptyAndNonEmpty()
    {
        var ct = TestContext.Current.CancellationToken;

        int? minEmpty = await _repository.Query()
            .Where(e => e.Name == "NON_EXISTENT")
            .MinOrNullAsync(e => e.NumericValue, ct);
        int? maxEmpty = await _repository.Query()
            .Where(e => e.Name == "NON_EXISTENT")
            .MaxOrNullAsync(e => e.NumericValue, ct);

        minEmpty.ShouldBeNull();
        maxEmpty.ShouldBeNull();

        int? minVal = await _repository.Query().MinOrNullAsync(e => e.NumericValue, ct);
        int? maxVal = await _repository.Query().MaxOrNullAsync(e => e.NumericValue, ct);

        minVal.ShouldNotBeNull();
        maxVal.ShouldNotBeNull();
        maxVal.Value.ShouldBeGreaterThanOrEqualTo(minVal.Value);
    }

    [Fact]
    public async Task CreateManyAsync_AcceptsIEnumerable_WithCancellationToken()
    {
        var ct = TestContext.Current.CancellationToken;
        var items = Enumerable.Range(100, 2)
            .Select(i => new TestEntity { Name = $"Item-{i}", NumericValue = i });

        await _repository.CreateManyAsync(items, ct);
        await _dbContext.SaveChangesAsync(ct);

        bool exists = await _repository.Query()
            .ExistsAsync(e => e.Name == "Item-100", ct);
        exists.ShouldBeTrue();
    }

    [Fact]
    public async Task Query_GetFirstOrNullAsync_ReturnsNullWhenEmpty_AndValueWhenFound()
    {
        var ct = TestContext.Current.CancellationToken;

        int? missing = await _repository.Query()
            .Where(e => e.Name == "NON_EXISTENT")
            .Select(e => e.NumericValue)
            .GetFirstOrNullAsync(ct);

        missing.ShouldBeNull();

        int? found = await _repository.Query()
            .Where(e => e.Name == "A")
            .Select(e => e.NumericValue)
            .GetFirstOrNullAsync(ct);

        found.ShouldNotBeNull();
    }

    [Fact]
    public async Task RemoveManyDirectIgnoringFiltersAsync_DeletesSoftDeletedMatchingRows()
    {
        var ct = TestContext.Current.CancellationToken;

        var deleted = await _repository.Query()
            .Where(e => e.Name == "A")
            .EnableTracking()
            .GetFirstOrDefaultAsync(ct);

        deleted.ShouldNotBeNull();
        deleted.IsDeleted = true;
        await _dbContext.SaveChangesAsync(ct);
        _dbContext.ChangeTracker.Clear();

        int normalDeleted = await _repository.RemoveManyDirectAsync(e => e.IsDeleted, ct);
        normalDeleted.ShouldBe(0);

        int purged = await _repository.RemoveManyDirectIgnoringFiltersAsync(
            e => e.IsDeleted,
            [TestDbContext.SoftDeleteFilter],
            ct);
        purged.ShouldBe(1);
    }

    [Fact]
    public async Task SumAsync_ShortType_And_NullSelectorGuards_WorkCleanly()
    {
        var ct = TestContext.Current.CancellationToken;

        long sumShort = await _repository.Query().SumAsync(e => (short)e.NumericValue, ct);
        sumShort.ShouldBe(10L);

        long sumNullable = await _repository.Query().SumAsync(e => (int?)e.NumericValue, ct);
        sumNullable.ShouldBe(10L);

        long sumEmptyNullable = await _repository.Query()
            .Where(e => e.Name == "NON_EXISTENT")
            .SumAsync(e => (int?)e.NumericValue, ct);
        sumEmptyNullable.ShouldBe(0L);

        await Should.ThrowAsync<ArgumentNullException>(() =>
            _repository.Query().SumAsync((System.Linq.Expressions.Expression<Func<TestEntity, long>>)null!, ct));
        await Should.ThrowAsync<ArgumentNullException>(() =>
            _repository.Query().MinOrNullAsync<int>(null!, ct));
        await Should.ThrowAsync<ArgumentNullException>(() =>
            _repository.Query().MaxOrNullAsync<int>(null!, ct));
    }

    private readonly record struct EntitySummaryDto(string Name, int NumericValue);

    [Fact]
    public async Task Query_GetFirstOrNullAsync_WorksForMultiPropertyStructDto()
    {
        var ct = TestContext.Current.CancellationToken;

        EntitySummaryDto? missing = await _repository.Query()
            .Where(e => e.Name == "NON_EXISTENT")
            .Select(e => new EntitySummaryDto(e.Name, e.NumericValue))
            .GetFirstOrNullAsync(ct);

        missing.ShouldBeNull();

        EntitySummaryDto? found = await _repository.Query()
            .Where(e => e.Name == "A")
            .Select(e => new EntitySummaryDto(e.Name, e.NumericValue))
            .GetFirstOrNullAsync(ct);

        found.ShouldNotBeNull();
        found.Value.Name.ShouldBe("A");
        found.Value.NumericValue.ShouldBe(1);
    }

    [Fact]
    public async Task Query_ChainedOrderBy_PreservesPrimarySortKey()
    {
        var ct = TestContext.Current.CancellationToken;

        await _repository.CreateAsync(new TestEntity { Name = "Z", NumericValue = 1 }, ct);
        await _dbContext.SaveChangesAsync(ct);

        var items = await _repository.Query()
            .Where(e => e.NumericValue <= 2)
            .OrderBy(e => e.NumericValue)
            .OrderByDesc(e => e.Name)
            .GetAllAsync(ct);

        items.Select(e => e.Name).ShouldBe(["Z", "A", "B"]);
    }

    [Fact]
    public async Task RepositoryBase_GetOneAsync_EnableTrackingTrue_TracksEntityEvenWhenDbContextDefaultsToNoTracking()
    {
        var ct = TestContext.Current.CancellationToken;
        var noTrackOptions = new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlite(_connection)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .Options;

        await using var noTrackCtx = new TestDbContext(noTrackOptions);
        var repo = new TestRepository(noTrackCtx);

        var tracked = await repo.GetOneAsync(e => e.Name == "A", enableTracking: true, ct);
        tracked.ShouldNotBeNull();
        noTrackCtx.Entry(tracked).State.ShouldBe(EntityState.Unchanged);

        tracked.NumericValue = 777;
        (await noTrackCtx.SaveChangesAsync(ct)).ShouldBe(1);
    }

    private sealed class ConcreteTestUnitOfWork(TestDbContext dbContext)
        : SharpPersistence.EfCore.UnitOfWork<TestDbContext>(dbContext);

    [Fact]
    public async Task RepositoryBase_ThenByAndThenByDesc_OrdersBySecondaryKey()
    {
        var ct = TestContext.Current.CancellationToken;
        _dbContext.TestEntities.Add(new TestEntity { Name = "Z", NumericValue = 1 });
        await _dbContext.SaveChangesAsync(ct);

        var ascItems = await _repository.Query()
            .Where(e => e.NumericValue <= 2)
            .OrderBy(e => e.NumericValue)
            .ThenBy(e => e.Name)
            .GetAllAsync(ct);
        ascItems.Select(e => e.Name).ShouldBe(["A", "Z", "B"]);

        var descItems = await _repository.Query()
            .Where(e => e.NumericValue <= 2)
            .OrderBy(e => e.NumericValue)
            .ThenByDesc(e => e.Name)
            .GetAllAsync(ct);
        descItems.Select(e => e.Name).ShouldBe(["Z", "A", "B"]);
    }

    [Fact]
    public async Task RepositoryBase_SumAsync_IntAndFloatOverloads_ComputeExactSums()
    {
        var ct = TestContext.Current.CancellationToken;
        var intSum = await _repository.Query().SumAsync(e => e.NumericValue, ct);
        intSum.ShouldBe(10);

        var nullableIntSum = await _repository.Query().SumAsync(e => (int?)e.NumericValue, ct);
        nullableIntSum.ShouldBe(10);

        var floatSum = await _repository.Query().SumAsync(e => (float)e.NumericValue, ct);
        floatSum.ShouldBe(10f);

        var nullableFloatSum = await _repository.Query().SumAsync(e => (float?)e.NumericValue, ct);
        nullableFloatSum.ShouldBe(10f);
    }

    [Fact]
    public async Task UnitOfWork_BeginTransactionAndSaveAsync_CommitsAndRollsBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var uow = new ConcreteTestUnitOfWork(_dbContext);

        await using (var tx = await uow.BeginTransactionAsync(ct))
        {
            _dbContext.TestEntities.Add(new TestEntity { Name = "RolledBack", NumericValue = 99 });
            await uow.SaveAsync(ct);
            await tx.RollbackAsync(ct);
        }

        _dbContext.ChangeTracker.Clear();
        (await _dbContext.TestEntities.AnyAsync(e => e.Name == "RolledBack", ct)).ShouldBeFalse();

        await using (var tx = await uow.BeginTransactionAsync(ct))
        {
            _dbContext.TestEntities.Add(new TestEntity { Name = "Committed", NumericValue = 100 });
            await uow.SaveAsync(ct);
            await tx.CommitAsync(ct);
        }

        (await _dbContext.TestEntities.AnyAsync(e => e.Name == "Committed", ct)).ShouldBeTrue();
    }
}
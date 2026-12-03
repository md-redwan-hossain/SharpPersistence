using Shouldly;

namespace SharpPersistence.Migrator.Tests;

public sealed class CliHelpTests
{
    [Theory]
    [InlineData("--help")]
    [InlineData("generate", "--help")]
    [InlineData("migrate", "--help")]
    [InlineData("undo", "--help")]
    [InlineData("repair", "--help")]
    [InlineData("adapt", "--help")]
    [InlineData("status", "--help")]
    [InlineData("pending-scripts", "--help")]
    [InlineData("pending-model-changes", "--help")]
    [InlineData("translate-ef-migrations", "--help")]
    [InlineData("translate-ef-configs", "--help")]
    [InlineData("annotate-entities", "--help")]
    [InlineData("sync-ef-history", "--help")]
    [InlineData("runlist", "--help")]
    [InlineData("runlist", "show", "--help")]
    [InlineData("runlist", "sync", "--help")]
    [InlineData("doctor", "--help")]
    [InlineData("config", "--help")]
    [InlineData("ui", "--help")]
    public async Task AllCommands_HelpFlag_ExitsZeroWithoutMarkupErrors(params string[] args)
    {
        var app = CliAppFactory.Create();
        var exitCode = await app.RunAsync(args);
        exitCode.ShouldBe(0);
    }
}
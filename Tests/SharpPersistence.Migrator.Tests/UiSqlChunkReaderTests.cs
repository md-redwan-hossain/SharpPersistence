using System.Text;
using SharpPersistence.Migrator.Cli.Ui;
using Shouldly;

namespace SharpPersistence.Migrator.Tests;

public sealed class UiSqlChunkReaderTests
{
    [Fact]
    public async Task ReadChunkAsync_MultiStrideAndUtf8BomMultibyte_SeeksExactLines()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempFile = Path.Combine(Path.GetTempPath(), $"sp_chunk_{Guid.NewGuid():N}.sql");
        try
        {
            var expectedLines = new List<string>(700);
            var sb = new StringBuilder();
            for (var i = 1; i <= 700; i++)
            {
                // Mix multibyte UTF-8 characters and CRLF/LF endings
                var line = i % 3 == 0
                    ? $"-- লাইন {i}: café 🚀 SELECT {i};"
                    : $"SELECT {i} AS line_num;";
                expectedLines.Add(line);
                sb.Append(line);
                sb.Append(i % 2 == 0 ? "\r\n" : "\n");
            }

            await File.WriteAllTextAsync(tempFile, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);

            var reader = new UiSqlChunkReader();
            var meta = await reader.GetMetaAsync(tempFile, ct);
            meta.TotalLines.ShouldBe(700);
            meta.TotalBytes.ShouldBeGreaterThan(0);

            // First chunk
            var first = await reader.ReadChunkAsync(tempFile, 0, 10, ct);
            first.LineOffset.ShouldBe(0);
            first.LineCount.ShouldBe(10);
            first.Lines.ShouldBe(expectedLines.Take(10).ToList());

            // Exact stride boundary (line index 256)
            var atStride = await reader.ReadChunkAsync(tempFile, UiSqlChunkReader.LineIndexStride, 5, ct);
            atStride.LineOffset.ShouldBe(UiSqlChunkReader.LineIndexStride);
            atStride.Lines.ShouldBe(expectedLines.Skip(UiSqlChunkReader.LineIndexStride).Take(5).ToList());

            // Deep mid-stride offset (line index 600)
            var deep = await reader.ReadChunkAsync(tempFile, 600, 15, ct);
            deep.LineOffset.ShouldBe(600);
            deep.Lines.ShouldBe(expectedLines.Skip(600).Take(15).ToList());

            // Tail clamp
            var tail = await reader.ReadChunkAsync(tempFile, 695, 50, ct);
            tail.LineOffset.ShouldBe(695);
            tail.LineCount.ShouldBe(5);
            tail.Lines.ShouldBe(expectedLines.Skip(695).ToList());
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task ReadChunkAsync_EmptyAndSingleLineNoTrailingNewline_HandledCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var emptyFile = Path.Combine(Path.GetTempPath(), $"sp_empty_{Guid.NewGuid():N}.sql");
        var singleFile = Path.Combine(Path.GetTempPath(), $"sp_single_{Guid.NewGuid():N}.sql");
        try
        {
            await File.WriteAllTextAsync(emptyFile, string.Empty, Encoding.UTF8, ct);
            await File.WriteAllTextAsync(singleFile, "SELECT 1;", Encoding.UTF8, ct);

            var reader = new UiSqlChunkReader();

            var emptyChunk = await reader.ReadChunkAsync(emptyFile, 0, 100, ct);
            emptyChunk.TotalLines.ShouldBe(0);
            emptyChunk.Lines.ShouldBeEmpty();

            var singleChunk = await reader.ReadChunkAsync(singleFile, 0, 100, ct);
            singleChunk.TotalLines.ShouldBe(1);
            singleChunk.Lines.ShouldBe(["SELECT 1;"]);
        }
        finally
        {
            if (File.Exists(emptyFile)) File.Delete(emptyFile);
            if (File.Exists(singleFile)) File.Delete(singleFile);
        }
    }

    [Fact]
    public async Task StreamSearchMatchesAsync_StreamsAllHitsAndDoneEvent()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempFile = Path.Combine(Path.GetTempPath(), $"sp_search_{Guid.NewGuid():N}.sql");
        try
        {
            await File.WriteAllLinesAsync(
                tempFile,
                [
                    "CREATE TABLE alpha (id int);",
                    "CREATE INDEX ix_alpha ON alpha (id);",
                    "CREATE TABLE beta (id int);",
                    "ALTER TABLE ALPHA ADD COLUMN note text;"
                ],
                Encoding.UTF8,
                ct);

            var hits = new List<UiSqlSearchHitDto>();
            UiSqlSearchDoneDto? done = null;

            await foreach (var item in UiSqlChunkReader.StreamSearchMatchesAsync(tempFile, "alpha", ct))
            {
                if (item.EventType == "match" && item.Data is UiSqlSearchHitDto hit)
                {
                    hits.Add(hit);
                }
                else if (item.EventType == "done" && item.Data is UiSqlSearchDoneDto summary)
                {
                    done = summary;
                }
            }

            hits.Select(static h => h.LineNumber).ShouldBe([1, 2, 4]);
            done.ShouldNotBeNull();
            done.ScannedLines.ShouldBe(4);
            done.MatchCount.ShouldBe(3);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task ReadChunkAsync_Utf16BomAndBareCrEndings_SeeksExactLinesAndReportsFileVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempFile = Path.Combine(Path.GetTempPath(), $"sp_utf16_{Guid.NewGuid():N}.sql");
        try
        {
            var expectedLines = new List<string>(300);
            var sb = new StringBuilder();
            for (var i = 1; i <= 300; i++)
            {
                var line = $"SELECT {i} AS row_num;";
                expectedLines.Add(line);
                sb.Append(line);
                if (i < 300)
                {
                    sb.Append(i % 3 == 0 ? "\r" : i % 2 == 0 ? "\r\n" : "\n");
                }
            }

            await File.WriteAllTextAsync(tempFile, sb.ToString(), Encoding.Unicode, ct);

            var reader = new UiSqlChunkReader();
            var first = await reader.ReadChunkAsync(tempFile, 0, 10, ct);
            first.TotalLines.ShouldBe(300);
            first.FileVersion.ShouldNotBeNullOrWhiteSpace();
            first.Lines.ShouldBe(expectedLines.Take(10).ToList());

            var deep = await reader.ReadChunkAsync(tempFile, 260, 10, ct);
            deep.LineOffset.ShouldBe(260);
            deep.Lines.ShouldBe(expectedLines.Skip(260).Take(10).ToList());
            deep.FileVersion.ShouldBe(first.FileVersion);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task StreamSearchMatchesAsync_PaginatesWithFromLineAndMaxMatches()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempFile = Path.Combine(Path.GetTempPath(), $"sp_search_page_{Guid.NewGuid():N}.sql");
        try
        {
            await File.WriteAllLinesAsync(
                tempFile,
                [
                    "CREATE TABLE alpha_1 (id int);",
                    "CREATE TABLE beta (id int);",
                    "CREATE TABLE alpha_2 (id int);",
                    "CREATE TABLE alpha_3 (id int);",
                    "CREATE TABLE alpha_4 (id int);"
                ],
                Encoding.UTF8,
                ct);

            var page1Hits = new List<UiSqlSearchHitDto>();
            UiSqlSearchDoneDto? page1Done = null;
            await foreach (var item in UiSqlChunkReader.StreamSearchMatchesAsync(tempFile, "alpha", ct, fromLine: 1, maxMatches: 2))
            {
                if (item.EventType == "match" && item.Data is UiSqlSearchHitDto hit) page1Hits.Add(hit);
                else if (item.EventType == "done" && item.Data is UiSqlSearchDoneDto done) page1Done = done;
            }

            page1Hits.Select(static h => h.LineNumber).ShouldBe([1, 3]);
            page1Done.ShouldNotBeNull();
            page1Done.HasMore.ShouldBeTrue();
            page1Done.NextFromLine.ShouldBe(4);

            var page2Hits = new List<UiSqlSearchHitDto>();
            UiSqlSearchDoneDto? page2Done = null;
            await foreach (var item in UiSqlChunkReader.StreamSearchMatchesAsync(tempFile, "alpha", ct, fromLine: page1Done.NextFromLine!.Value, maxMatches: 2))
            {
                if (item.EventType == "match" && item.Data is UiSqlSearchHitDto hit) page2Hits.Add(hit);
                else if (item.EventType == "done" && item.Data is UiSqlSearchDoneDto done) page2Done = done;
            }

            page2Hits.Select(static h => h.LineNumber).ShouldBe([4, 5]);
            page2Done.ShouldNotBeNull();
            page2Done.HasMore.ShouldBeFalse();
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task ReadStringChunk_And_StreamStringSearchMatchesAsync_PaginateCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var sql = "SELECT 1;\r\nCREATE TABLE items (id int);\rCREATE INDEX ix_items ON items (id);\nCREATE VIEW v_items AS SELECT * FROM items;";

        var chunk = UiSqlChunkReader.ReadStringChunk(sql, "dry-run.sql", 1, 2);
        chunk.TotalLines.ShouldBe(4);
        chunk.LineOffset.ShouldBe(1);
        chunk.Lines.ShouldBe([
            "CREATE TABLE items (id int);",
            "CREATE INDEX ix_items ON items (id);"
        ]);

        var hits = new List<UiSqlSearchHitDto>();
        UiSqlSearchDoneDto? done = null;
        await foreach (var item in UiSqlChunkReader.StreamStringSearchMatchesAsync(sql, "items", ct, fromLine: 1, maxMatches: 2))
        {
            if (item.EventType == "match" && item.Data is UiSqlSearchHitDto hit) hits.Add(hit);
            else if (item.EventType == "done" && item.Data is UiSqlSearchDoneDto summary) done = summary;
        }

        hits.Select(static h => h.LineNumber).ShouldBe([2, 3]);
        done.ShouldNotBeNull();
        done.HasMore.ShouldBeTrue();
        done.NextFromLine.ShouldBe(4);
    }
}

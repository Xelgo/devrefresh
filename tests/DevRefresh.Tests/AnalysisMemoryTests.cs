using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DevRefresh.Tests;

public sealed class AnalysisMemoryTests
{
    private static DataTable Rows(params Type[] types)
    {
        var table = new DataTable();
        foreach (var type in types) table.Columns.Add("c" + table.Columns.Count, type);
        return table;
    }

    [Fact]
    public async Task CatalogPreservesSchemaColumnOrderPrimaryKeyAndSizes()
    {
        using var columns = Rows(typeof(string), typeof(string), typeof(string), typeof(string),
            typeof(short), typeof(bool), typeof(bool), typeof(bool));
        columns.Rows.Add("dbo", "T", "Z", "int", 4, false, true, false);
        columns.Rows.Add("dbo", "T", "A", "nvarchar", -1, true, false, true);
        columns.Rows.Add("other", "T", "B", "int", 4, false, false, false);
        columns.Rows.Add("dbo", "U", "X", "int", 4, false, false, false);
        using var indexes = Rows(typeof(string), typeof(string), typeof(int), typeof(bool), typeof(string), typeof(byte));
        indexes.Rows.Add("dbo", "T", 3, true, "Z", 1);
        indexes.Rows.Add("dbo", "T", 3, true, "A", 2);
        indexes.Rows.Add("dbo", "T", 1, false, "A", 1);
        indexes.Rows.Add("other", "T", 1, false, "B", 1);
        indexes.Rows.Add("other", "T", 2, false, "C", 1);
        using var sizes = Rows(typeof(string), typeof(string), typeof(long), typeof(decimal), typeof(decimal), typeof(decimal));
        sizes.Rows.Add("dbo", "T", 4_000_000_000L, 1.125m, 2m, 3m);

        await using var reader = new DataTableReader([columns, indexes, sizes]);
        var catalog = await AnalysisCatalog.Read(reader, CancellationToken.None);
        Assert.Equal(3, catalog.Columns.Count);
        Assert.Equal(new ColumnShape("A", "nvarchar", -1, true, false, true), catalog.Columns[("dbo", "T")][1]);
        Assert.True(catalog.Columns[("dbo", "T")][0].Identity);
        Assert.Equal("X", Assert.Single(catalog.Columns[("dbo", "U")]).Name);
        Assert.Equal(["Z", "A"], catalog.Keys[("dbo", "T")]);
        Assert.Equal(["B"], catalog.Keys[("other", "T")]);
        Assert.False(catalog.Keys.ContainsKey(("dbo", "U")));
        Assert.Equal(new AnalysisCatalog.TableSize(4_000_000_000L, 1.125m, 2m, 3m), catalog.Sizes[("dbo", "T")]);
    }

    private static AnalyzedTable Table(string name) =>
        new(name, name, "dbo", name, "РегистрСведений", name, "Main", 1, true, null, null, null, null, 0,
            [new("Период", "_Period", "System", "Default", "datetime")],
            [new("Я", "nvarchar", -1, true, false, true), new("Id", "int", 4, false, true, false)],
            ["Id"], 10, 1, 1, 2, 2);

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public void SignatureMatchesPreviousUtf8Format(int count)
    {
        var tables = Enumerable.Range(0, count).Select(i => Table("Таблица📚" + i)).Reverse().ToArray();
        var text = string.Join("\n", tables.OrderBy(t => t.Schema+"."+t.Table, StringComparer.Ordinal)
            .SelectMany(t => t.Columns.Select(c => $"{t.Schema}.{t.Table}.{c.Name}|{c.SqlType}|{c.Length}|{c.Nullable}|{c.Identity}|{c.Computed}")));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))), StructureAnalyzer.Signature(tables));
    }

    [Fact]
    public async Task StreamedAnalysisSupportsLegacyFilesAndConcurrentReads()
    {
        using var app = new Factory();
        var jobs = app.Services.GetRequiredService<WorkflowService>();
        var legacy = Table(WorkflowRules.ObjectVersionsRegister) with
        {
            Reason = "Обязательная полная очистка при каждой актуализации.", CanSelect = false, DateColumn = "Old"
        };
        var id = Guid.NewGuid().ToString("N");
        var data = new AnalysisData(id, "test", "test.bak", "База", "1", 0, "sig", [legacy], [], "");
        await jobs.SaveAnalysis(data, CancellationToken.None);
        var directory = Path.Combine(app.DirectoryPath, "analyses");
        Assert.Equal(JsonSerializer.Serialize(data), await File.ReadAllTextAsync(Path.Combine(directory, id + ".json")));
        var reports = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => jobs.ReadAnalysis(id, CancellationToken.None)));
        Assert.All(reports, report => Assert.Same(reports[0], report));
        var table = Assert.Single(reports[0].Tables);
        Assert.True(table.CanSelect);
        Assert.Null(table.DateColumn);
        Assert.Null(table.Reason);
        Assert.Equal(legacy.Fields, table.Fields);
        await Assert.ThrowsAsync<InputException>(() => jobs.ReadAnalysis("../test", CancellationToken.None));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var other = data with { Id = Guid.NewGuid().ToString("N") };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => jobs.SaveAnalysis(other, cancelled.Token));
        Assert.Single(Directory.GetFiles(directory));
        await jobs.SaveAnalysis(other, CancellationToken.None);
        Assert.Equal(other.Id, (await jobs.ReadAnalysis(other.Id, CancellationToken.None)).Id);
    }
}

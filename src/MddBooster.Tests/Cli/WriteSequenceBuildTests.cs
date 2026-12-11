using MddBooster.Cli.Commands;

namespace MddBooster.Tests.Cli;

/// <summary>
/// A <c>writesequence</c> field — the position of the transaction that wrote the row, assigned by the database engine
/// and read for its order — carried through every target, for both dialects. Unlike the row version it is a real
/// column on both: SQL Server's <c>rowversion</c>, PostgreSQL's <c>xid8</c> filled by <c>pg_current_xact_id()</c>; and
/// it is one CLR type on both, because a reader compares it.
/// </summary>
[Collection(ConsoleCaptureCollection.Name)]
public sealed class WriteSequenceBuildTests
{
    // ChangeRecord: indexed, and read through a FullView over the table (its lookup).
    private const string Model = """
# Namespace: X

## Timestampable ::interface
- created_at: timestamp = now()
- updated_at: timestamp = now()

## Dataset : Timestampable
- id: identifier @pk @generated
- name: string(50)

## ChangeRecord : Timestampable
- id: identifier @pk @generated
- dataset_id: identifier @reference(Dataset)
- dataset_name: string(50) @lookup(dataset_id.name)
- seq: writesequence @index
""";

    private sealed record Output(string Root) : IDisposable
    {
        public string Read(params string[] path) => File.ReadAllText(Path.Combine([Root, .. path]));

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
        }
    }

    private static Output Build(string dialect, string model = Model)
    {
        var root = Path.Combine(Path.GetTempPath(), $"mdd-writesequence-{dialect}-{Guid.NewGuid():N}");
        var mddDir = Path.Combine(root, "mdd");
        Directory.CreateDirectory(mddDir);
        foreach (var d in new[] { "db", "entities", "ui" })
            Directory.CreateDirectory(Path.Combine(root, d));

        File.WriteAllText(Path.Combine(mddDir, "model.m3l.md"), model);
        File.WriteAllText(Path.Combine(mddDir, "mdd.json"), $$"""
{
  "sources": ["./model.m3l.md"],
  "targets": [
    { "type": "Sql", "dialect": "{{dialect}}", "projectPath": "../db", "emitSqlProj": false },
    { "type": "Model", "dialect": "{{dialect}}", "projectPath": "../entities", "namespace": "X.Entities", "dbContextName": "XDbContext" },
    { "type": "TypeScript", "outputPath": "../ui/types", "formsOutputPath": "../ui/forms",
      "formLayoutImport": "@example/layout", "formControlsImport": "@example/controls",
      "formSelectOptionsImport": "@example/enum-options" }
  ]
}
""");

        var output = new Output(root);
        Assert.Equal(0, new BuildCommand().Run(mddDir));
        return output;
    }

    [Fact]
    public void Sql_server_stores_the_write_sequence_in_an_indexed_rowversion_column()
    {
        using var o = Build("tsql");

        var table = o.Read("db", "dbo", "Tables_gen", "ChangeRecord.sql");
        Assert.Contains("[Seq] ROWVERSION NOT NULL", table);
        Assert.Contains("([Seq]", table);
    }

    [Fact]
    public void Postgres_stores_the_writing_transactions_id_in_an_indexed_column_its_views_read_as_any_other()
    {
        using var o = Build("postgres");

        var table = o.Read("db", "tables_gen", "change_record.sql");
        Assert.Contains("seq xid8 NOT NULL DEFAULT pg_current_xact_id()", table);
        Assert.Contains("(seq)", table);

        var view = o.Read("db", "views_gen", "change_record_full_view.sql");
        Assert.Contains("b.seq", view);
        Assert.DoesNotContain("xmin", view);
    }

    [Theory]
    [InlineData("tsql", "rowversion")]
    [InlineData("postgres", "xid8")]
    public void Both_entity_classes_carry_it_as_a_computed_long_of_the_columns_type_and_not_as_a_timestamp(string dialect, string storeType)
    {
        using var o = Build(dialect);

        foreach (var file in new[] { "ChangeRecord.cs", "ChangeRecordExt.cs" })
        {
            var cs = o.Read("entities", "Entity_gen", file).ReplaceLineEndings("\n");
            Assert.Contains(
                "    [DatabaseGenerated(DatabaseGeneratedOption.Computed)]\n" +
                $"    [Column(TypeName = \"{storeType}\")]\n" +
                "    public long Seq { get; set; }\n", cs);
            // Not the row version: no concurrency token, no ETag.
            Assert.DoesNotContain("[Timestamp]", cs);
            Assert.DoesNotContain("[Required]\n    public long Seq", cs);
        }
    }

    [Fact]
    public void Postgres_maps_it_to_its_own_column_on_the_table_and_the_view()
    {
        using var o = Build("postgres");
        const string Named = "builder.Property(x => x.Seq).HasColumnName(\"seq\");";

        Assert.Contains(Named, o.Read("entities", "Entity_gen", "ChangeRecordConfiguration.cs"));
        Assert.Contains(Named, o.Read("entities", "Entity_gen", "ChangeRecordExtConfiguration.cs"));
    }

    [Fact]
    public void TypeScript_types_it_as_a_number_marks_it_read_only_and_leaves_it_out_of_forms()
    {
        using var o = Build("tsql");

        Assert.Contains("Seq: number", o.Read("ui", "types", "entities_gen.ts"));

        var schema = o.Read("ui", "types", "field_schema_gen.ts").ReplaceLineEndings("\n");
        var record = schema[schema.IndexOf("  ChangeRecord: {", StringComparison.Ordinal)..];
        record = record[..record.IndexOf("\n  },", StringComparison.Ordinal)];
        var line = record.Split('\n').Single(l => l.TrimStart().StartsWith("Seq:", StringComparison.Ordinal));
        Assert.Contains("readOnly: true", line);
        Assert.DoesNotContain("required", line);

        Assert.DoesNotContain("Seq", o.Read("ui", "forms", "ChangeRecordForm_gen.tsx"));
    }
}

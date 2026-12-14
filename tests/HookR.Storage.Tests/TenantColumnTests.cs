using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// Card M3b-01: every table has a non-null tenant id, and every unique index includes it, on both providers. Primary
/// keys are globally unique version 7 GUIDs (ADR 0003), so they stand alone.
/// </summary>
public sealed class TenantColumnTests
{
    public static TheoryData<string> Providers => ["PostgreSQL", "SQL Server"];

    [Theory]
    [MemberData(nameof(Providers))]
    public void Every_table_has_a_required_tenant_id(string provider)
    {
        using var context = Model(provider);

        foreach (var entity in context.Model.GetEntityTypes())
        {
            var tenant = entity.FindProperty("TenantId").ShouldNotBeNull(entity.GetTableName());
            tenant.IsNullable.ShouldBeFalse(entity.GetTableName());
            tenant.GetColumnName().ShouldBe("tenant_id");
            tenant.GetMaxLength().ShouldBe(64);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public void Every_unique_index_leads_with_the_tenant_id(string provider)
    {
        using var context = Model(provider);

        var unique = context.Model.GetEntityTypes().SelectMany(e => e.GetIndexes()).Where(i => i.IsUnique).ToList();

        unique.ShouldNotBeEmpty();
        unique.ShouldAllBe(i => i.Properties[0].Name == "TenantId");
    }

    private static DbContext Model(string provider) => provider == "PostgreSQL"
        ? new HookR.Storage.Postgres.DesignTimeDbContextFactory().CreateDbContext([])
        : new HookR.Storage.SqlServer.DesignTimeDbContextFactory().CreateDbContext([]);
}

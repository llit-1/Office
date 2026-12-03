using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;

namespace Office.Server.TablePresets;

/// <summary>Создаёт таблицу пресетов таблиц, если её ещё нет.</summary>
public sealed class TablePresetSchemaInitializer(RKNETDBContext db)
{
    private const string SchemaSql = """
IF OBJECT_ID(N'[dbo].[OfficeTablePresets]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[OfficeTablePresets](
        [UserId] int NOT NULL,
        [TableKey] nvarchar(200) NOT NULL,
        [Data] nvarchar(max) NOT NULL,
        [UpdatedUtc] datetime2 NOT NULL,
        CONSTRAINT [PK_OfficeTablePresets] PRIMARY KEY ([UserId], [TableKey])
    );
END;
""";

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        db.Database.ExecuteSqlRawAsync(SchemaSql, cancellationToken);
}

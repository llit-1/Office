using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;

namespace Office.Server.StudyMenu;

public sealed class StudyMenuSchemaInitializer(RKNETDBContext db, ILogger<StudyMenuSchemaInitializer> logger)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        const string sql = """
IF OBJECT_ID(N'[dbo].[OfficeStudyMenuCategories]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[OfficeStudyMenuCategories](
        [Id] int IDENTITY(1,1) NOT NULL CONSTRAINT [PK_OfficeStudyMenuCategories] PRIMARY KEY,
        [ParentId] int NULL,
        [Title] nvarchar(100) NOT NULL,
        [SortOrder] int NOT NULL CONSTRAINT [DF_OfficeStudyMenuCategories_SortOrder] DEFAULT 0,
        [TildaUid] nvarchar(32) NULL,
        CONSTRAINT [FK_OfficeStudyMenuCategories_Parent] FOREIGN KEY ([ParentId]) REFERENCES [dbo].[OfficeStudyMenuCategories]([Id])
    );
END;

IF OBJECT_ID(N'[dbo].[OfficeStudyMenuItems]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[OfficeStudyMenuItems](
        [Id] int IDENTITY(1,1) NOT NULL CONSTRAINT [PK_OfficeStudyMenuItems] PRIMARY KEY,
        [Title] nvarchar(200) NOT NULL,
        [Composition] nvarchar(max) NOT NULL CONSTRAINT [DF_OfficeStudyMenuItems_Composition] DEFAULT N'',
        [Mark] nvarchar(60) NOT NULL CONSTRAINT [DF_OfficeStudyMenuItems_Mark] DEFAULT N'',
        [CharacteristicsJson] nvarchar(max) NOT NULL CONSTRAINT [DF_OfficeStudyMenuItems_Characteristics] DEFAULT N'[]',
        [IsHidden] bit NOT NULL CONSTRAINT [DF_OfficeStudyMenuItems_IsHidden] DEFAULT 0,
        [SortOrder] int NOT NULL CONSTRAINT [DF_OfficeStudyMenuItems_SortOrder] DEFAULT 0,
        [UpdatedAtUtc] datetime2 NOT NULL,
        [TildaUid] nvarchar(32) NULL
    );
END;

IF OBJECT_ID(N'[dbo].[OfficeStudyMenuItemCategories]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[OfficeStudyMenuItemCategories](
        [ItemId] int NOT NULL,
        [CategoryId] int NOT NULL,
        CONSTRAINT [PK_OfficeStudyMenuItemCategories] PRIMARY KEY ([ItemId], [CategoryId]),
        CONSTRAINT [FK_OfficeStudyMenuItemCategories_Items] FOREIGN KEY ([ItemId]) REFERENCES [dbo].[OfficeStudyMenuItems]([Id]) ON DELETE CASCADE,
        CONSTRAINT [FK_OfficeStudyMenuItemCategories_Categories] FOREIGN KEY ([CategoryId]) REFERENCES [dbo].[OfficeStudyMenuCategories]([Id]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_OfficeStudyMenuItemCategories_Category] ON [dbo].[OfficeStudyMenuItemCategories]([CategoryId]);
END;

IF OBJECT_ID(N'[dbo].[OfficeStudyMenuImages]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[OfficeStudyMenuImages](
        [ItemId] int NOT NULL CONSTRAINT [PK_OfficeStudyMenuImages] PRIMARY KEY,
        [ContentType] nvarchar(40) NOT NULL,
        [Data] varbinary(max) NOT NULL,
        [UpdatedAtUtc] datetime2 NOT NULL,
        CONSTRAINT [FK_OfficeStudyMenuImages_Items] FOREIGN KEY ([ItemId]) REFERENCES [dbo].[OfficeStudyMenuItems]([Id]) ON DELETE CASCADE
    );
END;

IF COL_LENGTH(N'[dbo].[OfficeStudyMenuImages]', N'ThumbnailData') IS NULL
    ALTER TABLE [dbo].[OfficeStudyMenuImages] ADD [ThumbnailContentType] nvarchar(40) NULL, [ThumbnailData] varbinary(max) NULL;

IF NOT EXISTS (SELECT 1 FROM [dbo].[OfficeRole] WHERE [Role] = N'StudyMenuEditor')
    INSERT INTO [dbo].[OfficeRole] ([Name], [Description], [Role], [Section])
    VALUES (N'Учебное меню - Редактирование', N'Позиции, категории и фото учебного меню', N'StudyMenuEditor', N'Учебное меню');
""";

        await db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
        logger.LogInformation("Study menu database schema is ready.");
    }
}

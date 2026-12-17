using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;

namespace Office.Server.Assistant;

/// <summary>
/// Схема AI с таблицами ИИ-ассистента и две роли в dbo.OfficeRole. Существующие роли и данные не меняются.
/// Первая версия раздела создавала таблицы dbo.OfficeAssistant*: они переносятся в AI вместе с данными.
/// Шаги идут отдельными пакетами: таблицу в схеме, которой ещё нет, SQL Server не скомпилирует.
/// </summary>
public sealed class AssistantSchemaInitializer(RKNETDBContext db, ILogger<AssistantSchemaInitializer> logger)
{
    internal const string CreateSchemaSql = """
IF SCHEMA_ID(N'AI') IS NULL
    EXEC(N'CREATE SCHEMA [AI] AUTHORIZATION [dbo]');
""";

    /// <summary>Перенос dbo.OfficeAssistant* в AI с переименованием таблиц, ключей и индексов. Одна транзакция.</summary>
    internal const string MoveFromDboSql = """
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'[dbo].[OfficeAssistantChats]', N'U') IS NOT NULL AND OBJECT_ID(N'[AI].[Chats]', N'U') IS NULL
BEGIN
    EXEC(N'ALTER SCHEMA [AI] TRANSFER [dbo].[OfficeAssistantChats]');
    EXEC sp_rename N'[AI].[OfficeAssistantChats]', N'Chats';
    EXEC sp_rename N'[AI].[PK_OfficeAssistantChats]', N'PK_AI_Chats';
    EXEC sp_rename N'[AI].[Chats].[IX_OfficeAssistantChats_User]', N'IX_AI_Chats_User', N'INDEX';
END;

IF OBJECT_ID(N'[dbo].[OfficeAssistantMessages]', N'U') IS NOT NULL AND OBJECT_ID(N'[AI].[Messages]', N'U') IS NULL
BEGIN
    EXEC(N'ALTER SCHEMA [AI] TRANSFER [dbo].[OfficeAssistantMessages]');
    EXEC sp_rename N'[AI].[OfficeAssistantMessages]', N'Messages';
    EXEC sp_rename N'[AI].[PK_OfficeAssistantMessages]', N'PK_AI_Messages';
    EXEC sp_rename N'[AI].[DF_OfficeAssistantMessages_TokensUsed]', N'DF_AI_Messages_TokensUsed';
    EXEC sp_rename N'[AI].[FK_OfficeAssistantMessages_Chats]', N'FK_AI_Messages_Chats';
    EXEC sp_rename N'[AI].[Messages].[IX_OfficeAssistantMessages_Chat]', N'IX_AI_Messages_Chat', N'INDEX';
END;

IF OBJECT_ID(N'[dbo].[OfficeAssistantAttachments]', N'U') IS NOT NULL AND OBJECT_ID(N'[AI].[Attachments]', N'U') IS NULL
BEGIN
    EXEC(N'ALTER SCHEMA [AI] TRANSFER [dbo].[OfficeAssistantAttachments]');
    EXEC sp_rename N'[AI].[OfficeAssistantAttachments]', N'Attachments';
    EXEC sp_rename N'[AI].[PK_OfficeAssistantAttachments]', N'PK_AI_Attachments';
    EXEC sp_rename N'[AI].[DF_OfficeAssistantAttachments_Truncated]', N'DF_AI_Attachments_Truncated';
    EXEC sp_rename N'[AI].[FK_OfficeAssistantAttachments_Messages]', N'FK_AI_Attachments_Messages';
    EXEC sp_rename N'[AI].[Attachments].[IX_OfficeAssistantAttachments_Message]', N'IX_AI_Attachments_Message', N'INDEX';
    EXEC sp_rename N'[AI].[Attachments].[IX_OfficeAssistantAttachments_User]', N'IX_AI_Attachments_User', N'INDEX';
END;

IF OBJECT_ID(N'[dbo].[OfficeAssistantQuotas]', N'U') IS NOT NULL AND OBJECT_ID(N'[AI].[Quotas]', N'U') IS NULL
BEGIN
    EXEC(N'ALTER SCHEMA [AI] TRANSFER [dbo].[OfficeAssistantQuotas]');
    EXEC sp_rename N'[AI].[OfficeAssistantQuotas]', N'Quotas';
    EXEC sp_rename N'[AI].[PK_OfficeAssistantQuotas]', N'PK_AI_Quotas';
END;

IF OBJECT_ID(N'[dbo].[OfficeAssistantUsage]', N'U') IS NOT NULL AND OBJECT_ID(N'[AI].[Usage]', N'U') IS NULL
BEGIN
    EXEC(N'ALTER SCHEMA [AI] TRANSFER [dbo].[OfficeAssistantUsage]');
    EXEC sp_rename N'[AI].[OfficeAssistantUsage]', N'Usage';
    EXEC sp_rename N'[AI].[PK_OfficeAssistantUsage]', N'PK_AI_Usage';
END;

COMMIT TRANSACTION;
""";

    internal const string CreateTablesSql = """
IF OBJECT_ID(N'[AI].[Chats]', N'U') IS NULL
BEGIN
    CREATE TABLE [AI].[Chats](
        [Id] int IDENTITY(1,1) NOT NULL CONSTRAINT [PK_AI_Chats] PRIMARY KEY,
        [UserId] int NOT NULL,
        [Title] nvarchar(200) NOT NULL,
        [CreatedAtUtc] datetime2 NOT NULL,
        [UpdatedAtUtc] datetime2 NOT NULL
    );
    CREATE INDEX [IX_AI_Chats_User] ON [AI].[Chats]([UserId], [UpdatedAtUtc]);
END;

IF OBJECT_ID(N'[AI].[Messages]', N'U') IS NULL
BEGIN
    CREATE TABLE [AI].[Messages](
        [Id] int IDENTITY(1,1) NOT NULL CONSTRAINT [PK_AI_Messages] PRIMARY KEY,
        [ChatId] int NOT NULL,
        [Role] nvarchar(20) NOT NULL,
        [Content] nvarchar(max) NOT NULL,
        [CreatedAtUtc] datetime2 NOT NULL,
        [TokensUsed] int NOT NULL CONSTRAINT [DF_AI_Messages_TokensUsed] DEFAULT 0,
        CONSTRAINT [FK_AI_Messages_Chats] FOREIGN KEY ([ChatId]) REFERENCES [AI].[Chats]([Id]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_AI_Messages_Chat] ON [AI].[Messages]([ChatId], [Id]);
END;

IF OBJECT_ID(N'[AI].[Attachments]', N'U') IS NULL
BEGIN
    CREATE TABLE [AI].[Attachments](
        [Id] int IDENTITY(1,1) NOT NULL CONSTRAINT [PK_AI_Attachments] PRIMARY KEY,
        [UserId] int NOT NULL,
        [MessageId] int NULL,
        [FileName] nvarchar(260) NOT NULL,
        [Text] nvarchar(max) NOT NULL,
        [Truncated] bit NOT NULL CONSTRAINT [DF_AI_Attachments_Truncated] DEFAULT 0,
        [CreatedAtUtc] datetime2 NOT NULL,
        CONSTRAINT [FK_AI_Attachments_Messages] FOREIGN KEY ([MessageId]) REFERENCES [AI].[Messages]([Id]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_AI_Attachments_Message] ON [AI].[Attachments]([MessageId]);
    CREATE INDEX [IX_AI_Attachments_User] ON [AI].[Attachments]([UserId], [MessageId]);
END;

IF OBJECT_ID(N'[AI].[Quotas]', N'U') IS NULL
    CREATE TABLE [AI].[Quotas](
        [UserId] int NOT NULL CONSTRAINT [PK_AI_Quotas] PRIMARY KEY,
        [MonthlyTokenLimit] bigint NOT NULL
    );

IF OBJECT_ID(N'[AI].[Usage]', N'U') IS NULL
    CREATE TABLE [AI].[Usage](
        [UserId] int NOT NULL,
        [Month] datetime2 NOT NULL,
        [TokensUsed] bigint NOT NULL,
        CONSTRAINT [PK_AI_Usage] PRIMARY KEY ([UserId], [Month])
    );

IF OBJECT_ID(N'[AI].[ModelAccess]', N'U') IS NULL
    CREATE TABLE [AI].[ModelAccess](
        [UserId] int NOT NULL CONSTRAINT [PK_AI_ModelAccess] PRIMARY KEY,
        [Models] nvarchar(400) NOT NULL
    );

IF COL_LENGTH(N'[AI].[Chats]', N'Mode') IS NULL
    ALTER TABLE [AI].[Chats] ADD [Mode] nvarchar(20) NOT NULL CONSTRAINT [DF_AI_Chats_Mode] DEFAULT N'fast';

IF COL_LENGTH(N'[AI].[Messages]', N'Reasoning') IS NULL
    ALTER TABLE [AI].[Messages] ADD [Reasoning] nvarchar(max) NULL;

IF OBJECT_ID(N'[AI].[Files]', N'U') IS NULL
BEGIN
    CREATE TABLE [AI].[Files](
        [Id] int IDENTITY(1,1) NOT NULL CONSTRAINT [PK_AI_Files] PRIMARY KEY,
        [UserId] int NOT NULL,
        [ChatId] int NOT NULL,
        [MessageId] int NULL,
        [FileName] nvarchar(200) NOT NULL,
        [ContentType] nvarchar(100) NOT NULL,
        [Content] varbinary(max) NOT NULL,
        [SizeBytes] int NOT NULL,
        [CreatedAtUtc] datetime2 NOT NULL,
        CONSTRAINT [FK_AI_Files_Chats] FOREIGN KEY ([ChatId]) REFERENCES [AI].[Chats]([Id]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_AI_Files_Chat] ON [AI].[Files]([ChatId], [MessageId]);
    CREATE INDEX [IX_AI_Files_Created] ON [AI].[Files]([CreatedAtUtc]);
END;
""";

    internal const string RolesSql = """
IF NOT EXISTS (SELECT 1 FROM [dbo].[OfficeRole] WHERE [Role] = N'Assistant')
    INSERT INTO [dbo].[OfficeRole] ([Name], [Description], [Role], [Section], [ExclusiveKey])
    VALUES (N'ИИ-ассистент - Доступ', N'Чат с ИИ-ассистентом в пределах личного лимита', N'Assistant', N'ИИ-ассистент', N'assistant');

IF NOT EXISTS (SELECT 1 FROM [dbo].[OfficeRole] WHERE [Role] = N'AssistantAdmin')
    INSERT INTO [dbo].[OfficeRole] ([Name], [Description], [Role], [Section], [ExclusiveKey])
    VALUES (N'ИИ-ассистент - Админ', N'Чат и лимиты пользователей', N'AssistantAdmin', N'ИИ-ассистент', N'assistant');
""";

    /// <summary>Готовые файлы ответов живут 30 дней.</summary>
    internal const string CleanupFilesSql = """
DELETE FROM [AI].[Files] WHERE [CreatedAtUtc] < DATEADD(day, -30, SYSUTCDATETIME());
""";

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await db.Database.ExecuteSqlRawAsync(CreateSchemaSql, cancellationToken);
        await db.Database.ExecuteSqlRawAsync(MoveFromDboSql, cancellationToken);
        await db.Database.ExecuteSqlRawAsync(CreateTablesSql, cancellationToken);
        await db.Database.ExecuteSqlRawAsync(RolesSql, cancellationToken);
        await db.Database.ExecuteSqlRawAsync(CleanupFilesSql, cancellationToken);
        logger.LogInformation("Assistant database schema AI is ready.");
    }
}

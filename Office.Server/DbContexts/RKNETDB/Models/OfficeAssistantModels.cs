using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Office.Server.DbContexts.RKNETDB.Models;

/// <summary>Таблицы ИИ-ассистента лежат в своей схеме AI, а не в dbo.</summary>
public static class AssistantDb
{
    public const string Schema = "AI";
}

/// <summary>Диалог пользователя с ИИ-ассистентом. Каждый видит только свои.</summary>
[Table("Chats", Schema = AssistantDb.Schema)]
public class OfficeAssistantChat
{
    [Key]
    public int Id { get; set; }

    public int UserId { get; set; }

    [MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>Режим ответа: ключ из AssistantOptions.Modes (fast, think, deep).</summary>
    [MaxLength(20)]
    public string Mode { get; set; } = "fast";

    public ICollection<OfficeAssistantMessage> Messages { get; set; } = new List<OfficeAssistantMessage>();
}

[Table("Messages", Schema = AssistantDb.Schema)]
public class OfficeAssistantMessage
{
    [Key]
    public int Id { get; set; }

    public int ChatId { get; set; }

    /// <summary>user или assistant, как в API модели.</summary>
    [MaxLength(20)]
    public string Role { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>Токены, списанные за ответ. У сообщений пользователя 0: расход считается по ответу.</summary>
    public int TokensUsed { get; set; }

    /// <summary>Рассуждения модели перед ответом. DeepSeek требует возвращать их в истории при работе с функциями.</summary>
    public string? Reasoning { get; set; }

    public OfficeAssistantChat Chat { get; set; } = null!;
    public ICollection<OfficeAssistantAttachment> Attachments { get; set; } = new List<OfficeAssistantAttachment>();
}

/// <summary>
/// Текст, извлечённый из прикреплённого файла. Сам файл не хранится. Пока файл не отправлен
/// в сообщении, MessageId пуст: так пользователь сразу видит, что файл прочитан.
/// </summary>
[Table("Attachments", Schema = AssistantDb.Schema)]
public class OfficeAssistantAttachment
{
    [Key]
    public int Id { get; set; }

    public int UserId { get; set; }
    public int? MessageId { get; set; }

    [MaxLength(260)]
    public string FileName { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;

    /// <summary>Текст не поместился в лимит и обрезан.</summary>
    public bool Truncated { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public OfficeAssistantMessage? Message { get; set; }
}

/// <summary>Личный месячный лимит. Нет строки, значит действует лимит по умолчанию из настроек.</summary>
[Table("Quotas", Schema = AssistantDb.Schema)]
public class OfficeAssistantQuota
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int UserId { get; set; }

    public long MonthlyTokenLimit { get; set; }
}

/// <summary>
/// Личный список моделей, на которых пользователю разрешено работать. Нет строки, значит режимы
/// доступны по ролям из настроек. Есть строка, значит открыты ровно режимы этих моделей, роли режима не учитываются.
/// </summary>
[Table("ModelAccess", Schema = AssistantDb.Schema)]
public class OfficeAssistantModelAccess
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int UserId { get; set; }

    /// <summary>Имена моделей через запятую, как в AssistantOptions: deepseek-flash, deepseek-v4-pro.</summary>
    [MaxLength(400)]
    public string Models { get; set; } = string.Empty;
}

/// <summary>Расход за месяц. Хранится отдельно от сообщений: удаление чата не возвращает лимит.</summary>
[Table("Usage", Schema = AssistantDb.Schema)]
public class OfficeAssistantUsage
{
    public int UserId { get; set; }

    /// <summary>Первое число месяца по Москве.</summary>
    public DateTime Month { get; set; }

    public long TokensUsed { get; set; }
}

/// <summary>
/// Файл, который ассистент собрал в ответ (xlsx, docx, csv). Скачать может только владелец.
/// Хранится 30 дней: старые удаляются при старте сервера и при создании нового файла.
/// MessageId заполняется, когда ответ сохранён; внешнего ключа на сообщения нет, только на чат,
/// чтобы у SQL Server не было двух каскадных путей удаления.
/// </summary>
[Table("Files", Schema = AssistantDb.Schema)]
public class OfficeAssistantFile
{
    [Key]
    public int Id { get; set; }

    public int UserId { get; set; }
    public int ChatId { get; set; }
    public int? MessageId { get; set; }

    [MaxLength(200)]
    public string FileName { get; set; } = string.Empty;

    [MaxLength(100)]
    public string ContentType { get; set; } = string.Empty;

    public byte[] Content { get; set; } = [];

    public int SizeBytes { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}

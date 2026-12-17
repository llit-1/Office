namespace Office.Server.Assistant;

/// <summary>
/// Настройки провайдера модели, секция «Assistant». Ключ лежит только в appsettings.Local.json.
/// Провайдер любой с API в формате OpenAI: DeepSeek, Qwen (DashScope) и другие.
/// </summary>
public sealed class AssistantOptions
{
    public const string SectionName = "Assistant";

    public string BaseUrl { get; set; } = "https://api.deepseek.com";
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>Модель для режимов, где своя не задана. deepseek-chat выведен DeepSeek из эксплуатации 24.07.2026.</summary>
    public string Model { get; set; } = "deepseek-flash";

    /// <summary>
    /// Режимы чата, которые выбирает пользователь. Ключ хранится в AI.Chats.Mode.
    /// Effort: none (без рассуждений), low, high, max. TokenWeight: во сколько раз токены режима дороже базовых,
    /// с этим весом они списываются с лимита. Roles: через запятую, кому режим доступен; пусто = всем.
    /// </summary>
    public Dictionary<string, AssistantModeOptions> Modes { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        [AssistantModeOptions.Fast] = new()
        {
            Title = "Быстро",
            Description = "Отвечает сразу. Для большинства вопросов.",
            Effort = "none",
            MaxOutputTokens = 8_000,
        },
        [AssistantModeOptions.Think] = new()
        {
            Title = "Думать",
            Description = "Сначала рассуждает: точнее в расчётах и сводках, но медленнее и тратит больше лимита.",
            Effort = "high",
            MaxOutputTokens = 32_000,
        },
        [AssistantModeOptions.Deep] = new()
        {
            Title = "Глубоко",
            Description = "Самая сильная модель с долгими рассуждениями. Дорогая: лимит тратится втрое быстрее.",
            Model = "deepseek-v4-pro",
            Effort = "max",
            TokenWeight = 3,
            MaxOutputTokens = 64_000,
            Roles = "AssistantAdmin",
        },
    };

    public AssistantModeOptions? FindMode(string? key) =>
        key is not null && Modes.TryGetValue(key, out var mode) ? mode : null;

    /// <summary>Модель, на которой работает режим.</summary>
    public string ModelOf(AssistantModeOptions mode) =>
        string.IsNullOrWhiteSpace(mode.Model) ? Model.Trim() : mode.Model.Trim();

    /// <summary>Все модели из режимов, без повторов, в порядке режимов.</summary>
    public IReadOnlyList<string> ModelNames() =>
        Modes.Values.Select(ModelOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Доступен ли режим. allowedModels null: личного списка нет, решают роли режима.
    /// Иначе режим открыт, только если его модель в списке, роли режима не учитываются.
    /// </summary>
    public bool IsModeAllowed(AssistantModeOptions mode, System.Security.Claims.ClaimsPrincipal user, IReadOnlyCollection<string>? allowedModels) =>
        allowedModels is null
            ? mode.IsAllowedFor(user)
            : allowedModels.Contains(ModelOf(mode), StringComparer.OrdinalIgnoreCase);

    /// <summary>Ключи режимов, доступных пользователю, в порядке из настроек.</summary>
    public List<string> AllowedModeKeys(System.Security.Claims.ClaimsPrincipal user, IReadOnlyCollection<string>? allowedModels) =>
        Modes.Where(x => IsModeAllowed(x.Value, user, allowedModels)).Select(x => x.Key).ToList();

    /// <summary>Необязательный прокси для запросов к провайдеру, если его заблокируют.</summary>
    public string? ProxyUrl { get; set; }

    public long DefaultMonthlyTokenLimit { get; set; } = 1_000_000;

    /// <summary>Сколько символов истории и файлов уходит в модель. ~3 символа на токен, окно DeepSeek 128K.</summary>
    public int MaxContextChars { get; set; } = 240_000;

    /// <summary>Сколько символов текста одного файла сохраняется, остальное обрезается.</summary>
    public int MaxAttachmentChars { get; set; } = 150_000;

    /// <summary>
    /// Предел файла. Без web.config IIS режет запросы больше ~28,6 МБ (maxAllowedContentLength),
    /// поэтому 25 МБ. Клиент проверяет то же значение до отправки.
    /// </summary>
    public int MaxAttachmentBytes { get; set; } = 25 * 1024 * 1024;

    /// <summary>Предел всего запроса загрузки: файл плюс заголовки multipart.</summary>
    public const int MaxUploadRequestBytes = 26 * 1024 * 1024;
    public int MaxAttachmentsPerMessage { get; set; } = 5;
    public int MaxMessageChars { get; set; } = 20_000;
    public int TimeoutSeconds { get; set; } = 300;

    public string SystemPrompt { get; set; } =
        "Ты ИИ-ассистент сотрудников компании во внутреннем портале. Отвечай по-русски, если тебя не попросили иначе. " +
        "Пиши по делу, оформляй ответ в Markdown: списки, таблицы, блоки кода. " +
        "Если пользователь прикрепил файлы, их текст приходит в сообщении в блоках «Файл: имя». " +
        "Таблицы Excel переданы построчно, ячейки разделены табуляцией. Если данных не хватает для ответа, так и скажи.";

    /// <summary>Сколько раз за один ответ модель может вызвать функции, прежде чем ей велят отвечать.</summary>
    public int MaxToolRounds { get; set; } = 5;

    /// <summary>Кусок документа библиотеки, который отдаётся модели за один вызов чтения.</summary>
    public int KnowledgePartChars { get; set; } = 20_000;

    /// <summary>Всего данных разделов портала на один ответ: дальше модель отвечает по полученному.</summary>
    public int MaxToolCharsPerAnswer { get; set; } = 100_000;

    /// <summary>Один результат функции длиннее обрезается: модель просят сузить запрос.</summary>
    public int MaxToolResultChars { get; set; } = 30_000;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>Режим чата: какая модель и насколько глубоко рассуждает.</summary>
public sealed class AssistantModeOptions
{
    public const string Fast = "fast";
    public const string Think = "think";
    public const string Deep = "deep";

    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>Пусто = AssistantOptions.Model.</summary>
    public string? Model { get; set; }

    /// <summary>none, low, high или max, как reasoning_effort у DeepSeek.</summary>
    public string Effort { get; set; } = "none";

    public double TokenWeight { get; set; } = 1;
    public int MaxOutputTokens { get; set; } = 8_000;

    /// <summary>Роли через запятую; пусто = всем пользователям ассистента.</summary>
    public string Roles { get; set; } = string.Empty;

    public bool Thinking => !string.Equals(Effort, "none", StringComparison.OrdinalIgnoreCase);

    public bool IsAllowedFor(System.Security.Claims.ClaimsPrincipal user)
    {
        var roles = Roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return roles.Length == 0 || roles.Any(user.IsInRole);
    }
}

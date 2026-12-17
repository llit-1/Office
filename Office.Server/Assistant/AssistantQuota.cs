using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;

namespace Office.Server.Assistant;

public sealed record AssistantUsageDto(long Used, long Limit, DateTime Month);

/// <summary>Месячный лимит токенов: личный, если задан, иначе общий из настроек.</summary>
public sealed class AssistantQuota(RKNETDBContext db, IOptions<AssistantOptions> options, TimeProvider clock)
{
    public DateTime CurrentMonth => AssistantClock.MonthStart(clock.GetUtcNow().UtcDateTime);

    public async Task<AssistantUsageDto> GetAsync(int userId, CancellationToken cancellationToken)
    {
        var month = CurrentMonth;
        var limit = await db.OfficeAssistantQuotas.AsNoTracking()
            .Where(x => x.UserId == userId)
            .Select(x => (long?)x.MonthlyTokenLimit)
            .FirstOrDefaultAsync(cancellationToken) ?? options.Value.DefaultMonthlyTokenLimit;
        var used = await db.OfficeAssistantUsage.AsNoTracking()
            .Where(x => x.UserId == userId && x.Month == month)
            .Select(x => x.TokensUsed)
            .FirstOrDefaultAsync(cancellationToken);
        return new AssistantUsageDto(used, limit, month);
    }

    /// <summary>
    /// Модели, которые администратор открыл пользователю. null: личного списка нет
    /// или в нём не осталось моделей из нынешних настроек, тогда действуют роли режимов.
    /// </summary>
    public async Task<IReadOnlyList<string>?> GetAllowedModelsAsync(int userId, CancellationToken cancellationToken)
    {
        var stored = await db.OfficeAssistantModelAccess.AsNoTracking()
            .Where(x => x.UserId == userId)
            .Select(x => x.Models)
            .FirstOrDefaultAsync(cancellationToken);
        return ParseModels(stored, options.Value);
    }

    public static IReadOnlyList<string>? ParseModels(string? stored, AssistantOptions settings)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        var known = settings.ModelNames();
        var models = stored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => known.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return models.Count == 0 ? null : models;
    }

    public async Task AddAsync(int userId, long tokens, CancellationToken cancellationToken)
    {
        if (tokens <= 0) return;
        var month = CurrentMonth;
        var row = await db.OfficeAssistantUsage.FirstOrDefaultAsync(x => x.UserId == userId && x.Month == month, cancellationToken);
        if (row is null)
        {
            db.OfficeAssistantUsage.Add(new OfficeAssistantUsage { UserId = userId, Month = month, TokensUsed = tokens });
        }
        else
        {
            row.TokensUsed += tokens;
        }
        await db.SaveChangesAsync(cancellationToken);
    }
}

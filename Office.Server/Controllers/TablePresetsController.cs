using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;

namespace Office.Server.Controllers;

/// <summary>
/// Пресеты таблиц, свои у каждого пользователя: за одним компьютером работают разные люди,
/// а хранилище браузера теряется при смене адреса портала и очистке данных.
/// </summary>
[Route("api/TablePresets")]
[ApiController]
[Authorize]
public class TablePresetsController(RKNETDBContext db) : ControllerBase
{
    public const int MaxKeyLength = 200;
    public const int MaxDataLength = 200_000;

    public sealed record TablePresetsDto(JsonElement? Presets);

    public sealed record SaveTablePresetsRequest(string Key, JsonElement Presets);

    [HttpGet]
    public async Task<ActionResult<TablePresetsDto>> Get([FromQuery] string key, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        var data = await db.OfficeTablePresets.AsNoTracking()
            .Where(x => x.UserId == userId && x.TableKey == key)
            .Select(x => x.Data)
            .FirstOrDefaultAsync(cancellationToken);

        return Ok(new TablePresetsDto(data == null ? null : JsonDocument.Parse(data).RootElement.Clone()));
    }

    [HttpPut]
    public async Task<IActionResult> Save([FromBody] SaveTablePresetsRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        if (string.IsNullOrWhiteSpace(request.Key) || request.Key.Length > MaxKeyLength)
            return BadRequest(new { message = "Неверный ключ таблицы." });

        var data = request.Presets.GetRawText();
        if (data.Length > MaxDataLength)
            return BadRequest(new { message = "Слишком много пресетов." });

        var row = await db.OfficeTablePresets.FirstOrDefaultAsync(x => x.UserId == userId && x.TableKey == request.Key, cancellationToken);
        if (row == null)
        {
            row = new OfficeTablePreset { UserId = userId, TableKey = request.Key };
            db.OfficeTablePresets.Add(row);
        }

        row.Data = data;
        row.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    private bool TryGetUserId(out int userId) =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}

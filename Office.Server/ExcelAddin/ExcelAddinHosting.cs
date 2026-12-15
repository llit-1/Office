using Microsoft.AspNetCore.StaticFiles;

namespace Office.Server.ExcelAddin;

/// <summary>
/// Надстройка Excel «DeepSeek для Excel» раздаётся порталом как статика из wwwroot/excel
/// (исходники в excel-addin, сборка npm run release). Файлы открываются без входа,
/// как и остальная статика, а Excel в браузере встраивает панель во фрейм со своих доменов.
/// </summary>
public static class ExcelAddinHosting
{
    public const string PathPrefix = "/excel";

    /// <summary>Домены, с которых Office в браузере показывает панели надстроек.</summary>
    public static readonly string[] OfficeFrameAncestors =
    [
        "https://*.officeapps.live.com",
        "https://*.office.com",
        "https://*.office365.com",
        "https://*.microsoft365.com",
        "https://*.cloud.microsoft",
        "https://*.sharepoint.com",
    ];

    /// <summary>
    /// Значение frame-ancestors для запроса: портальное везде, а для папки надстройки
    /// к нему добавляются домены Office. Остальной портал во фрейм Office не пускается.
    /// </summary>
    public static string FrameAncestors(PathString path, string portalAncestors) =>
        path.StartsWithSegments(PathPrefix)
            ? portalAncestors + " " + string.Join(" ", OfficeFrameAncestors)
            : portalAncestors;

    /// <summary>
    /// Стандартные типы файлов плюс .cmd: установщик надстройки скачивается с портала,
    /// а неизвестные расширения статика не отдаёт.
    /// </summary>
    public static FileExtensionContentTypeProvider ContentTypes()
    {
        var provider = new FileExtensionContentTypeProvider();
        provider.Mappings[".cmd"] = "application/octet-stream";
        return provider;
    }
}

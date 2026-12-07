using Microsoft.Extensions.Caching.Memory;
using Office.Server.Controllers;

namespace Office.Server.StudyMenu;

/// <summary>
/// Публичное меню в памяти сервера. Страницу открывают по QR без входа, и без кэша
/// каждый заход читал бы базу. Любая правка в редакторе кэш сбрасывает, поэтому
/// срок жизни нужен только на случай правки мимо портала, например прямо в базе.
/// </summary>
public sealed class StudyMenuPublicCache(IMemoryCache cache)
{
    private const string Key = "StudyMenu:public";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public bool TryGet(out StudyMenuDto menu) => cache.TryGetValue(Key, out menu!);

    public void Set(StudyMenuDto menu) => cache.Set(Key, menu, Lifetime);

    public void Invalidate() => cache.Remove(Key);
}

using System.Text.Json;
using Donskikh.Core.Database;

namespace Donskikh.Core.DJ;

/// <summary>
/// Синхронизация вместе с записью о том, что ей принадлежит, — одной транзакцией (W10 №13). Раньше плейлисты, оценки и
/// владелец записывались по очереди: обрыв посередине оставлял созданные списки «ничьими», и повтор заводил второй набор.
/// </summary>
public static partial class DJLibrarySync
{
    /// <summary>Настройка: что создала синхронизация с программой (<see cref="Ownership"/>).</summary>
    public static string OwnedKey(Source source) => $"win.djsync.{source.Key()}.owned";

    /// <summary>Корни зеркал версий 0.9–0.11 — без записи, что в них создано.</summary>
    public const string RootsKey = "win.djsync.roots";

    /// <summary>Применить библиотеку. Ошибка, отмена или обрыв процесса не меняют ничего.</summary>
    public static Result Synchronize(LibraryRepository repo, Library library, Source source, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); // окно закрыто, пока работа ждала очереди, — базу не трогаем
        return Saved(repo, source, owned =>
        {
            string? legacy = null;
            var roots = ReadRoots(repo.Setting(RootsKey));
            if (owned.Root == null && roots.Remove(source.Key(), out var old))
            {
                // Что в зеркале 0.9–0.11 создано синхронизацией, не записано — отдаём его пользователю.
                legacy = ReleaseLegacyRoot(repo, source, old);
                repo.SetSetting(RootsKey, JsonSerializer.Serialize(roots));
            }
            return Apply(repo, library, source, owned, ct) with { Legacy = legacy };
        });
    }

    /// <summary>«Убрать» в вопросе о пропавших плейлистах. Владение читается заново: пока вопрос открыт, оно могло измениться.</summary>
    public static int RemoveStale(LibraryRepository repo, Source source, IEnumerable<string> keys) =>
        Saved(repo, source, owned => RemoveStale(repo, owned, keys));

    /// <summary>«Убрать раздел».</summary>
    public static string? RemoveSection(LibraryRepository repo, Source source) =>
        Saved(repo, source, owned => RemoveSection(repo, source, owned));

    private static T Saved<T>(LibraryRepository repo, Source source, Func<Ownership, T> change)
    {
        using var work = CriticalWork.Begin($"синхронизация {source.Key()}");
        return repo.Atomically(() =>
        {
            var owned = Ownership.FromJson(repo.Setting(OwnedKey(source)));
            var result = change(owned);
            repo.SetSetting(OwnedKey(source), owned.ToJson());
            return result;
        });
    }

    private static Dictionary<string, long> ReadRoots(string? json)
    {
        try { return json == null ? [] : JsonSerializer.Deserialize<Dictionary<string, long>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}

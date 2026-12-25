using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Database;

/// <summary>Несколько действий с медиатекой одной транзакцией.</summary>
public sealed partial class LibraryRepository
{
    private SqliteTransaction? _outer;

    /// <summary>
    /// Всё внутри <paramref name="work"/> сохраняется вместе или не сохраняется вовсе (ошибка, отмена, обрыв процесса).
    /// Методы репозитория со своей транзакцией (<see cref="Begin"/>) внутри становятся её точками сохранения: вложенных
    /// транзакций у SQLite нет.
    /// </summary>
    public T Atomically<T>(Func<T> work)
    {
        using var tx = Begin();
        var result = work();
        tx.Commit();
        return result;
    }

    /// <summary>Транзакция метода: самостоятельная или, внутри <see cref="Atomically{T}"/>, точка сохранения общей.</summary>
    private Step Begin() => new(this);

    private sealed class Step : IDisposable
    {
        private const string Name = "step"; // одноимённые точки SQLite вкладывает: действует ближайшая
        private readonly LibraryRepository _repo;
        private readonly SqliteTransaction _tx;
        private readonly bool _nested;
        private bool _done;

        public Step(LibraryRepository repo)
        {
            _repo = repo;
            _nested = repo._outer != null;
            if (_nested) (_tx = repo._outer!).Save(Name);
            else repo._outer = _tx = repo.C.BeginTransaction();
        }

        public void Commit()
        {
            if (_nested) _tx.Release(Name); else _tx.Commit();
            _done = true;
        }

        public void Dispose()
        {
            if (!_nested)
            {
                _repo._outer = null;
                _tx.Dispose(); // не завершённая — откатывается
            }
            else if (!_done)
            {
                // Диск переполнен — SQLite уже откатил всё сам; причину сбоя этой ошибкой не заслоняем.
                try { _tx.Rollback(Name); _tx.Release(Name); } catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { }
            }
        }

        public static implicit operator SqliteTransaction(Step step) => step._tx;
    }
}

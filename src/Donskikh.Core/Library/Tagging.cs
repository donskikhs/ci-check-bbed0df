namespace Donskikh.Core.Library;

/// <summary>
/// TagLibSharp на испорченных файлах бросает не только свои исключения (CorruptFile, UnsupportedFormat), но и
/// KeyNotFound, IndexOutOfRange, Overflow, Argument… Найдено проверкой битых файлов (0.15.0): один битый OGG
/// останавливал сканирование всей папки. Чтение тегов не должно ронять ничего — такой файл читается без тегов.
/// </summary>
public static class Tagging
{
    public static bool IsReadFailure(Exception ex) => ex is not (OutOfMemoryException or OperationCanceledException);
}

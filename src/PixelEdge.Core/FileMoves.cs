namespace PixelEdge.Core;

internal static class FileMoves
{
    /// <summary>
    /// A rename within one volume is atomic on both systems. On Windows a virus scanner may hold a new file for a moment,
    /// so a refused rename is tried again.
    /// </summary>
    public static async Task MoveAsync(string from, string to, bool overwrite, CancellationToken stop)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(from, to, overwrite);
                return;
            }
            catch (Exception e) when (attempt < 20 && OperatingSystem.IsWindows()
                && (e is UnauthorizedAccessException || (e is IOException io && StoreLocks.IsInUse(io))))
            {
                await Task.Delay(10 * attempt, stop);
            }
        }
    }
}

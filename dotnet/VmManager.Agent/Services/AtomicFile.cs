namespace VmManager.Agent.Services;

public static class AtomicFile
{
    private const int Attempts = 6;

    public static void Replace(string tempPath, string destinationPath)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tempPath, destinationPath, true);
                return;
            }
            catch (Exception ex)
                when (ex is UnauthorizedAccessException or IOException && attempt < Attempts)
            {
                Thread.Sleep(25 * attempt);
            }
        }
    }
}

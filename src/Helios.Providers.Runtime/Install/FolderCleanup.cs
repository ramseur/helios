// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Providers.Runtime.Install;

public static class FolderCleanup
{
    /// <summary>Deletes a folder, retrying briefly because antivirus can hold new files open. Gives up quietly; staging is also cleared at start-up.</summary>
    public static void DeleteQuietly(string path)
    {
        for (var attempt = 1; attempt <= 5 && Directory.Exists(path); attempt++)
        {
            try { Directory.Delete(path, recursive: true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100 * attempt); }
        }
    }
}

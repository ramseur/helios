// SPDX-License-Identifier: BUSL-1.1
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace Helios.Host;

/// <summary>
/// Looks after the data folder before anything uses it: checks it can be written to, and holds a lock so that only one Helios runs on it at a time.
/// Two copies on the same folder would fight over the database and the sign-in keys. Release the lock by disposing it.
/// </summary>
public sealed class DataFolderGuard : IDisposable
{
    public const string LockFileName = "helios.lock";

    private readonly FileStream? _lock;

    private DataFolderGuard(FileStream? lockFile) => _lock = lockFile;

    /// <summary>Throws <see cref="DataFolderException"/> with a plain explanation when the folder is unusable or already in use.</summary>
    public static DataFolderGuard Acquire(string dataFolder, int attempts = 5, TimeSpan? pause = null)
    {
        var wait = pause ?? TimeSpan.FromMilliseconds(250);
        try { Directory.CreateDirectory(Path.Combine(dataFolder, "keys")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new DataFolderException($"Helios cannot create its data folder at {dataFolder}. Check that the account running Helios may write there. ({e.Message})");
        }

        CheckWritable(dataFolder, attempts, wait);
        CheckWritable(Path.Combine(dataFolder, "keys"), attempts, wait);

        var lockPath = Path.Combine(dataFolder, LockFileName);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                return new DataFolderGuard(stream);
            }
            catch (IOException) when (attempt < attempts) { Thread.Sleep(wait); }
            catch (IOException)
            {
                throw new DataFolderException($"Another copy of Helios is already using {dataFolder}. Stop it first, or start this one with its own data folder (Helios:DatabasePath).");
            }
            catch (UnauthorizedAccessException e)
            {
                throw new DataFolderException($"Helios cannot write in its data folder at {dataFolder}. Check that the account running Helios may write there. ({e.Message})");
            }
        }
    }

    /// <summary>Writes and deletes a small file, trying a few times: antivirus programs sometimes hold a new file for a moment.</summary>
    private static void CheckWritable(string folder, int attempts, TimeSpan pause)
    {
        var probe = Path.Combine(folder, $".write-test-{Environment.ProcessId}");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt < attempts) { Thread.Sleep(pause); continue; }
                throw new DataFolderException($"Helios cannot write to {folder}. Check that the account running Helios may write there, and that antivirus is not blocking it. ({e.Message})");
            }
        }
    }

    public void Dispose() => _lock?.Dispose();
}

/// <summary>The data folder cannot be used. The message is written for the person who starts Helios.</summary>
public sealed class DataFolderException(string message) : Exception(message);

/// <summary>
/// Stores the sign-in keys through another repository, trying again when the file is briefly locked (antivirus scanning a new key file is the usual cause).
/// </summary>
public sealed class RetryingXmlRepository(IXmlRepository inner, int attempts = 5, TimeSpan? pause = null) : IXmlRepository
{
    private readonly TimeSpan _pause = pause ?? TimeSpan.FromMilliseconds(250);

    public IReadOnlyCollection<XElement> GetAllElements() => inner.GetAllElements();

    public void StoreElement(XElement element, string friendlyName)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                inner.StoreElement(element, friendlyName);
                return;
            }
            catch (Exception e) when (attempt < attempts && e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(_pause * attempt);
            }
        }
    }
}

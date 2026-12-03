// SPDX-License-Identifier: BUSL-1.1
using System.Xml.Linq;
using Helios.Host;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace Helios.Tests.Unit;

public sealed class DataFolderGuardTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "helios-guard-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* best effort */ }
    }

    [Fact]
    public void A_free_folder_is_created_and_locked()
    {
        using var guard = DataFolderGuard.Acquire(_folder);

        Assert.True(Directory.Exists(Path.Combine(_folder, "keys")));
        Assert.True(File.Exists(Path.Combine(_folder, DataFolderGuard.LockFileName)));
    }

    [Fact]
    public void A_second_copy_on_the_same_folder_is_refused_with_a_plain_message()
    {
        using var first = DataFolderGuard.Acquire(_folder);

        var e = Assert.Throws<DataFolderException>(() => DataFolderGuard.Acquire(_folder, attempts: 2, pause: TimeSpan.FromMilliseconds(1)));
        Assert.Contains("Another copy of Helios", e.Message);
    }

    [Fact]
    public void Stopping_the_first_copy_frees_the_folder_for_the_next()
    {
        DataFolderGuard.Acquire(_folder).Dispose();

        using var again = DataFolderGuard.Acquire(_folder);
    }

    [Fact]
    public void A_folder_that_cannot_be_created_says_so()
    {
        var file = Path.Combine(Path.GetTempPath(), "helios-guard-file-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "not a folder");
        try
        {
            var e = Assert.Throws<DataFolderException>(() => DataFolderGuard.Acquire(Path.Combine(file, "data")));
            Assert.Contains("cannot", e.Message);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Storing_a_key_is_retried_when_the_file_is_briefly_locked()
    {
        var inner = new FlakyRepository(failures: 2);
        var repository = new RetryingXmlRepository(inner, attempts: 5, pause: TimeSpan.FromMilliseconds(1));

        repository.StoreElement(new XElement("key"), "key-1");

        Assert.Equal(3, inner.Calls);
        Assert.Single(inner.Stored);
    }

    [Fact]
    public void Storing_a_key_still_fails_when_the_lock_never_clears()
    {
        var inner = new FlakyRepository(failures: 100);
        var repository = new RetryingXmlRepository(inner, attempts: 3, pause: TimeSpan.FromMilliseconds(1));

        Assert.Throws<IOException>(() => repository.StoreElement(new XElement("key"), "key-1"));
        Assert.Equal(3, inner.Calls);
    }

    private sealed class FlakyRepository(int failures) : IXmlRepository
    {
        public int Calls { get; private set; }
        public List<XElement> Stored { get; } = [];

        public IReadOnlyCollection<XElement> GetAllElements() => Stored;

        public void StoreElement(XElement element, string friendlyName)
        {
            Calls++;
            if (Calls <= failures) throw new IOException("The process cannot access the file because it is being used by another process.");
            Stored.Add(element);
        }
    }
}

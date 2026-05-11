using System.IO;
using JetBrains.Annotations;
using NUnit.Framework;

namespace AdGoBye.Tests;

[TestFixture]
[TestSubject(typeof(Live.ContentWatcher))]
public class LiveTest
{
    [Test]
    public void GetDataPathReturnsDataPathForDataEvent()
    {
        var dataPath = Path.Combine("cache", "content", "1", "__data");

        Assert.That(Live.ContentWatcher.GetDataPath(dataPath), Is.EqualTo(dataPath));
    }

    [Test]
    public void GetDataPathUsesSiblingDataFileForInfoFallback()
    {
        var infoPath = Path.Combine("cache", "content", "1", "__info");
        var dataPath = Path.Combine("cache", "content", "1", "__data");

        Assert.That(Live.ContentWatcher.GetDataPath(infoPath), Is.EqualTo(dataPath));
    }

    [Test]
    public void GetDataPathIgnoresUnrelatedFiles()
    {
        var lockPath = Path.Combine("cache", "content", "1", "__lock");

        Assert.That(Live.ContentWatcher.GetDataPath(lockPath), Is.Null);
    }
}

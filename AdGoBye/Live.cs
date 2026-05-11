using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// ReSharper disable FunctionNeverReturns

namespace AdGoBye;

public static class Live
{
    private const string LoadStartIndicator = "[Behaviour] Preparing assets...";
    private const string LoadStopIndicator = "Entering world";
    private static readonly EventWaitHandle Ewh = new(true, EventResetMode.ManualReset);
    private static CancellationTokenSource _logwatcherStoppingToken = new();

    public static void RegisterLiveServices(this IServiceCollection services)
    {
        services.AddHostedService<LogFileWatcher>();
        services.AddHostedService<Logwatcher>();
        services.AddHostedService<ContentWatcher>();
    }

    internal class ContentWatcher(ILogger<ContentWatcher> logger, Indexer indexer, Patcher patcher) : BackgroundService
    {
        private const string DataFileName = "__data";
        private const string InfoFileName = "__info";
        private static readonly ConcurrentDictionary<string, byte> PendingContentPaths = new();
        private static readonly ConcurrentDictionary<string, byte> ProcessedContentPaths = new();

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Run(() =>
            {
                using var watcher = new FileSystemWatcher(indexer.WorkingDirectory);

                watcher.NotifyFilter = NotifyFilters.Attributes
                                       | NotifyFilters.CreationTime
                                       | NotifyFilters.DirectoryName
                                       | NotifyFilters.FileName
                                       | NotifyFilters.LastAccess
                                       | NotifyFilters.LastWrite
                                       | NotifyFilters.Security
                                       | NotifyFilters.Size;

                // "Cancellation is cooperative and is not forced on the listener.
                // The listener determines how to gracefully terminate in response to a cancellation request."
                //
                // Nothing consumes this token, this suggestion is not useful.
                // ReSharper disable MethodSupportsCancellation
                watcher.Created += (_, e) => QueueParse(e.FullPath);
                watcher.Changed += (_, e) => QueueParse(e.FullPath);
                watcher.Renamed += (_, e) => QueueParse(e.FullPath);
                watcher.Deleted += (_sender, e) => Task.Run(
                    () =>
                    {
                        var dataPath = GetDataPath(e.FullPath);
                        if (dataPath is null) return;
                        logger.LogTrace("File removal: {directory}", e.FullPath);
                        ProcessedContentPaths.TryRemove(dataPath, out _);
                        indexer.RemoveFromIndex(dataPath);
                    });
                // ReSharper restore MethodSupportsCancellation

                watcher.Error += (_, e) =>
                {
                    switch (e.GetException())
                    {
                        case InternalBufferOverflowException:
                            logger.LogError(
                                "FileSystemWatcher's internal buffer experienced an overflow, we may have missed some file events!\n" +
                                "Your Indexer state may not correct anymore, restart if something doesn't work.\n" +
                                "If you experience this often, please tell us at https://github.com/AdGoBye/AdGoBye/issues.");
                            break;
                        default:
                            logger.LogError("FileSystemWatcher threw an exception: {exception}", e);
                            break;
                    }
                };

                watcher.Filter = "*";
                watcher.IncludeSubdirectories = true;
                watcher.EnableRaisingEvents = true;
                while (!stoppingToken.IsCancellationRequested)
                {
                    watcher.WaitForChanged(WatcherChangeTypes.Created, 500);
                }
            });
        }

        internal static string? GetDataPath(string path)
        {
            return Path.GetFileName(path) switch
            {
                DataFileName => path,
                InfoFileName => Path.Combine(Path.GetDirectoryName(path)!, DataFileName),
                _ => null
            };
        }

        private void QueueParse(string eventPath)
        {
            var dataPath = GetDataPath(eventPath);
            if (dataPath is null) return;
            if (ProcessedContentPaths.ContainsKey(dataPath)) return;
            _ = Task.Run(() => ParseFile(dataPath));
        }

        private async Task ParseFile(string path)
        {
            if (!PendingContentPaths.TryAdd(path, 0)) return;
            var done = false;
            try
            {
                while (!done)
                {
                    try
                    {
                        indexer.AddToIndex(path);
                        Ewh.WaitOne();
                        var newContent = indexer.GetFromIndex(path);
                        if (newContent is not null)
                        {
                            patcher.PatchContent(newContent);
                            ProcessedContentPaths.TryAdd(path, 0);
                        }
                        done = true;
                    }
                    catch (EndOfStreamException)
                    {
                        await Task.Delay(500);
                    }
                }
            }
            finally
            {
                PendingContentPaths.TryRemove(path, out _);
            }
        }
    }

    internal class LogFileWatcher(ILogger<LogFileWatcher> logger, Indexer indexer) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Run(() =>
            {
                using var watcher = new FileSystemWatcher(indexer.WorkingDirectory);
                watcher.NotifyFilter = NotifyFilters.FileName;
                watcher.Filter = "*.txt";
                watcher.IncludeSubdirectories = false;
                watcher.Created += (_, e) =>
                {
                    _logwatcherStoppingToken.Cancel();
                    _logwatcherStoppingToken = new CancellationTokenSource();

                    // Assuming a new log file means a client restart, it's likely not loading any file.
                    // Let's take initiative and free any tasks.
                    Ewh.Set();

                    logger.LogTrace("Rotated log parsing to {file}", e.Name);
                };
                watcher.EnableRaisingEvents = true;

                while (!stoppingToken.IsCancellationRequested)
                {
                    watcher.WaitForChanged(WatcherChangeTypes.Created, 500);
                }
            });
        }
    }

    internal class Logwatcher(ILogger<Logwatcher> logger, Indexer indexer) : BackgroundService
    {
        private static StreamReader GetLogStream(string logFile)
        {
            var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var sr = new StreamReader(fs);
            sr.BaseStream.Seek(0, SeekOrigin.End);
            return sr;
        }

        private string GetNewestLog()
        {
            return new DirectoryInfo(indexer.WorkingDirectory).GetFiles("*.txt")
                .OrderByDescending(file => file.CreationTimeUtc).First().FullName;
        }


        protected override async Task ExecuteAsync(CancellationToken applicationQuitToken)
        {
            var logPath = GetNewestLog();
            var sr = GetLogStream(logPath);
            logger.LogTrace("Now reading logfile {path}", logPath);
            while (!_logwatcherStoppingToken.IsCancellationRequested || !applicationQuitToken.IsCancellationRequested)
            {
                var output = await sr.ReadToEndAsync(applicationQuitToken);
                var lines = output.Split(Environment.NewLine);
                foreach (var line in lines)
                {
                    switch (line)
                    {
                        case not null when line.Contains(LoadStartIndicator):
                            logger.LogTrace("Expecting world load: {msg}", line);
                            Ewh.Reset();
                            break;
                        case not null when line.Contains(LoadStopIndicator):
                            logger.LogTrace("Expecting world load finish: {msg}", line);
                            Ewh.Set();
                            break;
                    }
                }

                await Task.Delay(300, applicationQuitToken);
            }
        }
    }
}

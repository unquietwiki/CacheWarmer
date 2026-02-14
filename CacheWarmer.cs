// CacheWarmer
// Michael Adams (unquietwiki.com) & Claude Code
// February 2026

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration;

namespace CacheWarmer;

public static partial class NativeMethods
{
    const uint GENERIC_READ = 0x80000000;
    const uint FILE_SHARE_READ = 0x00000001;
    const uint OPEN_EXISTING = 3;
    const uint PAGE_READONLY = 0x02;
    const uint FILE_MAP_READ = 0x0004;
    const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr CreateFileMappingW(
        IntPtr hFile, IntPtr lpAttributes, uint flProtect,
        uint dwMaximumSizeHigh, uint dwMaximumSizeLow, IntPtr lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr MapViewOfFile(
        IntPtr hFileMappingObject, uint dwDesiredAccess,
        uint dwFileOffsetHigh, uint dwFileOffsetLow, nuint dwNumberOfBytesToMap);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetFileSize(IntPtr hFile, out uint lpFileSizeHigh);

    public static unsafe bool WarmFile(string path, long maxFileSizeBytes)
    {
        var hFile = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ,
            IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero);

        if (hFile == new IntPtr(-1))
            return false;

        uint sizeHigh;
        uint sizeLow = GetFileSize(hFile, out sizeHigh);

        if (sizeLow == 0 && sizeHigh == 0)
        {
            CloseHandle(hFile);
            return true;
        }

        long totalSize = ((long)sizeHigh << 32) | sizeLow;

        if (totalSize > maxFileSizeBytes)
        {
            CloseHandle(hFile);
            return false; // Skip files exceeding size limit
        }

        var hMapping = CreateFileMappingW(hFile, IntPtr.Zero, PAGE_READONLY, 0, 0, IntPtr.Zero);
        if (hMapping == IntPtr.Zero)
        {
            CloseHandle(hFile);
            return false;
        }

        var view = MapViewOfFile(hMapping, FILE_MAP_READ, 0, 0, 0);
        if (view == IntPtr.Zero)
        {
            CloseHandle(hMapping);
            CloseHandle(hFile);
            return false;
        }

        // Touch each page to fault it into the filesystem cache
        byte* ptr = (byte*)view.ToPointer();

        for (long offset = 0; offset < totalSize; offset += 4096)
        {
            _ = ptr[offset];
        }

        UnmapViewOfFile(view);
        CloseHandle(hMapping);
        CloseHandle(hFile);
        return true;
    }
}

public class CacheWarmerConfig
{
    public string[] Paths { get; set; } = [];
    public string[] Extensions { get; set; } = [];
    public int DelayBetweenPassesSeconds { get; set; } = 300;
    public int MaxParallelism { get; set; } = 0; // 0 = auto-detect (half of CPU cores)
    public long MaxFileSizeBytes { get; set; } = 2L * 1024 * 1024 * 1024; // 2 GB default
}

public class Program
{
    private static string[] ValidateAndNormalizePaths(string[] paths)
    {
        var validPaths = new List<string>();

        foreach (var path in paths)
        {
            try
            {
                // Convert to absolute path and normalize
                var fullPath = Path.GetFullPath(path);

                // Verify it exists and is a directory
                if (!Directory.Exists(fullPath))
                {
                    Console.WriteLine($"Warning: Path does not exist or is not a directory: {path}");
                    continue;
                }

                validPaths.Add(fullPath);
            }
            catch (Exception ex) when (ex is ArgumentException or System.Security.SecurityException or NotSupportedException)
            {
                Console.WriteLine($"Warning: Invalid path '{path}': {ex.Message}");
            }
        }

        return validPaths.ToArray();
    }

    public static async Task Main(string[] args)
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .Build();

        var settings = new CacheWarmerConfig();
        config.GetSection("CacheWarmer").Bind(settings);

        // Auto-detect parallelism based on CPU cores if set to 0
        if (settings.MaxParallelism == 0)
        {
            settings.MaxParallelism = Math.Max(1, Environment.ProcessorCount / 2);
        }

        // Allow command-line override: CacheWarmer.exe [path] [path2] ...
        if (args.Length > 0)
            settings.Paths = ValidateAndNormalizePaths(args);
        else
            settings.Paths = ValidateAndNormalizePaths(settings.Paths);

        if (settings.Paths.Length == 0)
        {
            Console.WriteLine("Error: No valid paths specified. Provide paths via command line or appsettings.json");
            return;
        }

        if (settings.Extensions.Length == 0)
        {
            Console.WriteLine("Error: No file extensions specified. Add extensions to appsettings.json or use \"*\" for all files");
            return;
        }

        // Validate numeric settings
        if (settings.MaxParallelism < 1 || settings.MaxParallelism > 640)
        {
            Console.WriteLine($"Error: MaxParallelism must be between 1 and 64 (got {settings.MaxParallelism})");
            return;
        }

        if (settings.DelayBetweenPassesSeconds < 0)
        {
            Console.WriteLine($"Error: DelayBetweenPassesSeconds cannot be negative (got {settings.DelayBetweenPassesSeconds})");
            return;
        }

        if (settings.MaxFileSizeBytes < 0)
        {
            Console.WriteLine($"Error: MaxFileSizeBytes cannot be negative (got {settings.MaxFileSizeBytes})");
            return;
        }

        Console.WriteLine("=== CacheWarmer ===");
        Console.WriteLine("Michael Adams (unquietwiki.com) & Claude Code, Feb 2026");
        Console.WriteLine($"Paths:       {string.Join(", ", settings.Paths)}");
        Console.WriteLine($"Extensions:  {string.Join(", ", settings.Extensions)}");
        Console.WriteLine($"Parallelism: {settings.MaxParallelism} ({Environment.ProcessorCount} cores detected)");
        Console.WriteLine($"Max file size:    {settings.MaxFileSizeBytes / (1024.0 * 1024):F0} MB");
        Console.WriteLine($"Delay:       {settings.DelayBetweenPassesSeconds}s between passes");
        Console.WriteLine("Press Ctrl+C to stop.");
        Console.WriteLine();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            Console.WriteLine("\nShutting down...");
        };

        var extensions = new HashSet<string>(
            settings.Extensions.Select(e => e.StartsWith('.') ? e : "." + e),
            StringComparer.OrdinalIgnoreCase);

        bool processAllFiles = settings.Extensions.Contains("*");

        int pass = 0;

        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                pass++;
                var sw = Stopwatch.StartNew();

                var files = settings.Paths
                    .Where(Directory.Exists)
                    .SelectMany(p => Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories))
                    .Where(f => processAllFiles || extensions.Contains(Path.GetExtension(f)))
                    .ToList();

                int warmed = 0;
                int failed = 0;

                Parallel.ForEach(files,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = settings.MaxParallelism,
                        CancellationToken = cts.Token
                    },
                    file =>
                    {
                        if (NativeMethods.WarmFile(file, settings.MaxFileSizeBytes))
                            Interlocked.Increment(ref warmed);
                        else
                            Interlocked.Increment(ref failed);
                    });

                sw.Stop();

                Console.WriteLine(
                    $"[Pass {pass}] {warmed} files cached, {failed} failed — {sw.Elapsed.TotalSeconds:F1}s");

                await Task.Delay(TimeSpan.FromSeconds(settings.DelayBetweenPassesSeconds), cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Clean exit
        }

        Console.WriteLine($"Stopped after {pass} passes.");
    }
}

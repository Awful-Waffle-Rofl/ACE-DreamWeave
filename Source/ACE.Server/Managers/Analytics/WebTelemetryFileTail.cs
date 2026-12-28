using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace ACE.Server.Managers.Analytics
{
    /// <summary>New complete lines read from one file, ending at <see cref="EndOffset"/>.</summary>
    internal sealed class TailChunk
    {
        public string Path;
        public long EndOffset;
        public IReadOnlyList<byte[]> Lines;
        public int OverlongSkipped;
    }

    /// <summary>
    /// Reads the dated NDJSON files dw-relay appends to (<c>&lt;base&gt;.yyyy-MM-dd</c>, UTC date). <see cref="ReadNew"/>
    /// returns only complete lines past the last committed offset and never moves an offset; the caller calls
    /// <see cref="Commit"/> after it has stored the rows. The relay writes open-append-close, so a partial last line
    /// can be on disk at any moment and is left for the next pass.
    /// </summary>
    internal sealed class WebTelemetryFileTail
    {
        internal const int MaxBytesPerFilePerPass = 4 * 1024 * 1024;
        internal const int KeepDays = 7;

        private const string DateFormat = "yyyy-MM-dd";
        private readonly Dictionary<string, long> _offsets = new Dictionary<string, long>(StringComparer.Ordinal);

        public WebTelemetryFileTail(string basePath)
        {
            BasePath = basePath ?? throw new ArgumentNullException(nameof(basePath));
        }

        public string BasePath { get; }

        public string PathFor(DateTime utcDate)
            => BasePath + "." + utcDate.ToString(DateFormat, CultureInfo.InvariantCulture);

        public IReadOnlyList<TailChunk> ReadNew(DateTime nowUtc)
        {
            var window = new[] { PathFor(nowUtc.Date.AddDays(-1)), PathFor(nowUtc.Date) };

            foreach (var key in new List<string>(_offsets.Keys))
                if (Array.IndexOf(window, key) < 0)
                    _offsets.Remove(key);

            var chunks = new List<TailChunk>();
            foreach (var path in window)
            {
                var chunk = ReadFile(path);
                if (chunk != null)
                    chunks.Add(chunk);
            }
            return chunks;
        }

        public void Commit(TailChunk chunk)
        {
            _offsets[chunk.Path] = chunk.EndOffset;
        }

        private TailChunk ReadFile(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return null;

                _offsets.TryGetValue(path, out var offset);

                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (fs.Length < offset)
                        offset = 0; // replaced or truncated: start over

                    long remaining = fs.Length - offset;
                    if (remaining <= 0)
                        return null;

                    fs.Seek(offset, SeekOrigin.Begin);
                    var buf = new byte[(int)Math.Min(MaxBytesPerFilePerPass, remaining)];
                    int read = 0;
                    while (read < buf.Length)
                    {
                        int n = fs.Read(buf, read, buf.Length - read);
                        if (n <= 0)
                            break;
                        read += n;
                    }

                    int lastNl = Array.LastIndexOf(buf, (byte)'\n', read - 1 < 0 ? 0 : read - 1, read);
                    if (read == 0 || lastNl < 0)
                    {
                        if (read == MaxBytesPerFilePerPass)
                            return new TailChunk { Path = path, EndOffset = offset + read, Lines = new byte[0][], OverlongSkipped = 1 };
                        return null; // only a partial line so far
                    }

                    var lines = new List<byte[]>();
                    int start = 0;
                    for (int i = 0; i <= lastNl; i++)
                    {
                        if (buf[i] != (byte)'\n')
                            continue;
                        int end = i;
                        if (end > start && buf[end - 1] == (byte)'\r')
                            end--;
                        if (end > start)
                        {
                            var line = new byte[end - start];
                            Buffer.BlockCopy(buf, start, line, 0, line.Length);
                            lines.Add(line);
                        }
                        start = i + 1;
                    }

                    return new TailChunk { Path = path, EndOffset = offset + lastNl + 1, Lines = lines, OverlongSkipped = 0 };
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return null; // transient or unreadable (different uid on the shared volume); try again next pass
            }
        }

        public int DeleteOldFiles(DateTime nowUtc)
        {
            var dir = Path.GetDirectoryName(BasePath);
            if (string.IsNullOrEmpty(dir))
                dir = ".";
            var name = Path.GetFileName(BasePath);
            var cutoff = nowUtc.Date.AddDays(-KeepDays);
            var prefix = name + ".";
            int deleted = 0;

            List<string> files;
            try { files = new List<string>(Directory.EnumerateFiles(dir, name + ".*")); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return 0; }

            foreach (var file in files)
            {
                var fileName = Path.GetFileName(file);
                if (!fileName.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                var suffix = fileName.Substring(prefix.Length);
                if (!DateTime.TryParseExact(suffix, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    continue;
                if (date >= cutoff)
                    continue;
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            }
            return deleted;
        }
    }
}

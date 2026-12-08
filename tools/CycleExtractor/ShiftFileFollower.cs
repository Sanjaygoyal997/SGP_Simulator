using System.Text;

namespace CycleExtractor;

/// <summary>A data row of a shift file, with the header of the file it came from.</summary>
public sealed record ShiftRow(string File, string[] Header, string[] Values);

/// <summary>
/// Follows the current shift file of a folder (the newest .txt) the way a tail does: every call returns the
/// complete rows added since the last call. When the logger starts a new shift file, the rest of the old one is
/// read first, then the new one from its header.
/// </summary>
public sealed class ShiftFileFollower(string folder)
{
    private string? _path;
    private long _offset;
    private string[]? _header;

    public string? CurrentFile => _path;

    /// <param name="startAtEnd">For the first file only: skip the rows already in it.</param>
    public List<ShiftRow> ReadNew(bool startAtEnd)
    {
        var rows = new List<ShiftRow>();
        var newest = NewestFile();
        if (newest is null) return rows;
        if (_path is null) Open(newest, startAtEnd);

        ReadLines(rows);
        if (!string.Equals(newest, _path, StringComparison.OrdinalIgnoreCase))
        {
            Open(newest, startAtEnd: false);
            ReadLines(rows);
        }
        return rows;
    }

    private string? NewestFile()
    {
        if (!Directory.Exists(folder)) return null;
        return new DirectoryInfo(folder).EnumerateFiles("*.txt", SearchOption.TopDirectoryOnly)
            .OrderByDescending(file => file.LastWriteTimeUtc).ThenByDescending(file => file.Name)
            .FirstOrDefault()?.FullName;
    }

    private void Open(string path, bool startAtEnd)
    {
        _path = path;
        _offset = 0;
        _header = null;
        if (!startAtEnd) return;
        // Read only the header, then continue after the last complete row already in the file.
        using var stream = OpenShared(path);
        var header = ReadLine(stream);
        if (header is null) return;
        _header = header.Split('\t');
        _offset = Math.Max(stream.Position, AfterLastNewline(stream));
    }

    private void ReadLines(List<ShiftRow> rows)
    {
        using var stream = OpenShared(_path!);
        if (stream.Length < _offset)
        {
            // The file was replaced or cut: read it again from its header.
            _offset = 0;
            _header = null;
        }
        if (stream.Length == _offset) return;
        stream.Seek(_offset, SeekOrigin.Begin);
        var bytes = new byte[stream.Length - _offset];
        stream.ReadExactly(bytes);
        var complete = Array.LastIndexOf(bytes, (byte)'\n') + 1;
        if (complete == 0) return; // only a row still being written
        _offset += complete;
        foreach (var raw in Encoding.Latin1.GetString(bytes, 0, complete).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (_header is null) _header = line.Split('\t');
            else rows.Add(new ShiftRow(_path!, _header, line.Split('\t')));
        }
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static string? ReadLine(FileStream stream)
    {
        var bytes = new List<byte>();
        int value;
        while ((value = stream.ReadByte()) >= 0 && value != '\n') bytes.Add((byte)value);
        return value < 0 ? null : Encoding.Latin1.GetString(bytes.ToArray()).TrimEnd('\r');
    }

    private static long AfterLastNewline(FileStream stream)
    {
        const int chunk = 64 * 1024;
        for (var end = stream.Length; end > 0; end -= chunk)
        {
            var start = Math.Max(0, end - chunk);
            var bytes = new byte[end - start];
            stream.Seek(start, SeekOrigin.Begin);
            stream.ReadExactly(bytes);
            var index = Array.LastIndexOf(bytes, (byte)'\n');
            if (index >= 0) return start + index + 1;
        }
        return 0;
    }
}

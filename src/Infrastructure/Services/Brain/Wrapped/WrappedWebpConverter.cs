using System.Diagnostics;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

/// JPEG → WebP, 640×480, through whichever local tool exists: cwebp, ImageMagick
/// (`magick` or `convert`) or ffmpeg. The CLI carries no image codec of its own;
/// adding one (SkiaSharp or ImageSharp) is a dependency decision that has not
/// been made, and these tools are on most developer machines.
public sealed class WrappedWebpConverter
{
    private readonly (string Exe, Func<string, string, string[]> Args)? _tool;

    public WrappedWebpConverter()
    {
        _tool = Find();
    }

    public bool Available => _tool is not null;

    public string? ToolName => _tool?.Exe;

    public const string MissingHint =
        "No WebP converter found. Install one of cwebp (libwebp), ImageMagick or ffmpeg to make thumbnails.";

    private static (string, Func<string, string, string[]>)? Find()
    {
        var candidates = new (string Exe, string Probe, Func<string, string, string[]> Args)[]
        {
            ("cwebp", "-version", (i, o) => ["-quiet", "-q", "72", "-resize", "640", "480", i, "-o", o]),
            ("magick", "-version", (i, o) => [i, "-resize", "640x480", "-quality", "72", o]),
            ("convert", "-version", (i, o) => [i, "-resize", "640x480", "-quality", "72", o]),
            ("ffmpeg", "-version", (i, o) => ["-y", "-loglevel", "error", "-i", i, "-vf", "scale=640:480", "-quality", "72", o]),
        };
        foreach (var c in candidates)
        {
            // On Windows `convert` is the FAT-to-NTFS disk tool, not ImageMagick.
            if (c.Exe == "convert" && OperatingSystem.IsWindows()) continue;
            if (Run(c.Exe, [c.Probe], TimeSpan.FromSeconds(10)) == 0) return (c.Exe, c.Args);
        }

        return null;
    }

    public async Task<byte[]> ConvertAsync(byte[] jpeg, string workDir, CancellationToken ct = default)
    {
        if (_tool is not { } tool) throw new InvalidOperationException(MissingHint);
        Directory.CreateDirectory(workDir);
        var stem = Path.Combine(workDir, Guid.NewGuid().ToString("N"));
        var input = stem + ".jpg";
        var output = stem + ".webp";
        try
        {
            await File.WriteAllBytesAsync(input, jpeg, ct);
            var code = await Task.Run(() => Run(tool.Exe, tool.Args(input, output), TimeSpan.FromMinutes(1)), ct);
            if (code != 0 || !File.Exists(output)) throw new InvalidOperationException($"{tool.Exe} could not write WebP (exit {code}).");
            var bytes = await File.ReadAllBytesAsync(output, ct);
            if (!WrappedJson.IsWebp(bytes)) throw new InvalidOperationException($"{tool.Exe} did not produce WebP.");
            return bytes;
        }
        finally
        {
            File.Delete(input);
            File.Delete(output);
        }
    }

    private static int Run(string exe, string[] args, TimeSpan timeout)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return -1;
            p.StandardOutput.ReadToEndAsync();
            p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeout))
            {
                try { p.Kill(true); } catch (InvalidOperationException) { }
                return -1;
            }

            return p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return -1;
        }
    }
}

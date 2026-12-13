using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using XcpCam.Core;

namespace XcpCam.Rendering;

internal sealed record VideoFrame(int Width, int Height, int Pitch, byte[] Pixels)
{
    public void Validate()
    {
        if(Width < 2 || Height < 2 || (Width & 1) != 0 || (Height & 1) != 0 || Pitch < 4L * Width ||
            Pixels.LongLength < (long)(Height - 1) * Pitch + 4L * Width)
            throw new InvalidOperationException(I18n.T("render.format"));
    }

    public static void RequireFormat(int dxgiFormat)
    {
        if(dxgiFormat is not (24 or 28 or 29 or 87 or 88 or 91 or 93))
            throw new InvalidOperationException(I18n.T("render.unsupported_format", dxgiFormat));
    }

    public void Normalize(int dxgiFormat)
    {
        RequireFormat(dxgiFormat);
        Validate();
        if(dxgiFormat is 87 or 88 or 91 or 93) return; // B8G8R8A8 / B8G8R8X8, UNORM or SRGB
        for(int y = 0; y < Height; y++)
        {
            var row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(Pixels.AsSpan(y * Pitch, Width * 4));
            if(dxgiFormat == 24) // R10G10B10A2_UNORM, red in the least significant bits
            {
                foreach(ref uint pixel in row)
                    pixel = (ToByte(pixel) << 16) | (ToByte(pixel >> 10) << 8) | ToByte(pixel >> 20)
                        | (((pixel >> 30) * 85u) << 24);
            }
            else
            {
                foreach(ref uint pixel in row)
                    pixel = (pixel & 0xFF00FF00u) | ((pixel & 0xFFu) << 16) | ((pixel >> 16) & 0xFFu);
            }
        }

        static uint ToByte(uint channel) => ((channel & 1023u) * 255u + 511u) / 1023u;
    }

    public bool IsBlack()
    {
        for(int y = 0; y < Height; y++)
        {
            var row = Pixels.AsSpan(y * Pitch, Width * 4);
            foreach(uint pixel in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(row))
                if((pixel & 0x00FFFFFF) != 0) return false;
        }
        return true;
    }

    // A held frame can have minor TAA noise. Detect visible movement without rejecting identical adjacent shots.
    public double ChangedFraction(VideoFrame later)
    {
        if(Width != later.Width || Height != later.Height) throw new InvalidOperationException(I18n.T("render.format"));
        int changed = 0, total = 0;
        for(int y = 0; y < Height; y += 3)
        for(int x = 0; x < Width; x += 3)
        {
            int a = y * Pitch + 4 * x, b = y * later.Pitch + 4 * x;
            int difference = 0;
            for(int c = 0; c < 3; c++) difference += Math.Abs(Pixels[a + c] - later.Pixels[b + c]);
            if(difference > 54) changed++;
            total++;
        }
        return (double)changed / total;
    }
}

/// <summary>One frame in flight. Only the framework thread can publish a completed file.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class VideoOutput : IDisposable
{
    private readonly BlockingCollection<(int Index, VideoFrame Frame)> _input = new(1);
    private readonly string _path, _partial;
    private readonly Task _worker;
    private volatile int _written;
    private bool _disposed, _published;
    public int Written => _written;
    private volatile string _stage = "idle";
    public string Stage => _stage;

    public VideoOutput(string path, RenderSchedule schedule)
    {
        _path = Path.GetFullPath(path);
        if(File.Exists(_path) || !Directory.Exists(Path.GetDirectoryName(_path))) throw new IOException(I18n.T("render.path"));
        _partial = Path.Combine(Path.GetDirectoryName(_path)!, $".xcpcam-{Guid.NewGuid():N}.mp4");
        using(File.Open(_partial, FileMode.CreateNew, FileAccess.Write)) { }
        _worker = Task.Factory.StartNew(() => Encode(schedule), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Encode(RenderSchedule schedule)
    {
        MediaFoundationWriter? writer = null;
        try
        {
            foreach(var (index, frame) in _input.GetConsumingEnumerable())
            {
                if(writer == null)
                {
                    _stage = "create";
                    writer = new MediaFoundationWriter(_partial, frame.Width, frame.Height, schedule);
                }
                _stage = "write";
                writer.Write(index, frame);
                // Publish the acknowledgement only after the sample owns its copy of the pixels.
                _written = index + 1;
                if(_written == schedule.Count) { _stage = "finalize"; writer.Finish(); return; }
                _stage = "idle";
            }
        }
        finally { writer?.Dispose(); }
    }

    public void Submit(int index, VideoFrame frame)
    {
        frame.Validate();
        if(index != _written || !_input.TryAdd((index, frame))) throw new InvalidOperationException(I18n.T("render.order"));
    }

    public bool Finished
    {
        get
        {
            if(!_worker.IsCompleted) return false;
            _worker.GetAwaiter().GetResult();
            return true;
        }
    }

    public void Publish()
    {
        if(_disposed || !Finished || new FileInfo(_partial).Length == 0) throw new InvalidOperationException(I18n.T("render.order"));
        File.Move(_partial, _path);
        _published = true;
    }

    public void Dispose()
    {
        if(_disposed) return;
        _disposed = true;
        _input.CompleteAdding();
        _ = _worker.ContinueWith(task =>
        {
            _ = task.Exception;
            _input.Dispose();
            if(!_published)
            {
                try { File.Delete(_partial); }
                catch(IOException) { }
                catch(UnauthorizedAccessException) { }
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}

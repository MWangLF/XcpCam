using System;
using System.Runtime.InteropServices;
using XcpCam.Core;

namespace XcpCam.Rendering;

/// <summary>H.264 sink writer. All calls, including shutdown, run on the same MTA worker.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class MediaFoundationWriter : IDisposable
{
    private const string Video = "73646976-0000-0010-8000-00aa00389b71";
    private const string H264 = "34363248-0000-0010-8000-00aa00389b71";
    private const string Rgb32 = "00000016-0000-0010-8000-00aa00389b71";
    private static readonly Guid Major = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid Bitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid Interlace = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid Size = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid Rate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid Aspect = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private readonly RenderSchedule _schedule;
    private readonly int _width, _height;
    private int _stream;
    private readonly ISinkWriter _writer;
    private int _next;

    public MediaFoundationWriter(string path, int width, int height, RenderSchedule schedule)
    {
        _schedule = schedule;
        _width = width;
        _height = height;
        MFStartup(0x20070, 0);
        try
        {
            MFCreateSinkWriterFromURL(path, 0, 0, out _writer);
            SetFormat(true);
            SetFormat(false);
            _writer.BeginWriting();
        }
        catch { Dispose(); throw; }

        void SetFormat(bool output)
        {
            MFCreateMediaType(out var type);
            try
            {
                type.SetGUID(Major, new Guid(Video));
                type.SetGUID(Subtype, new Guid(output ? H264 : Rgb32));
                type.SetUINT32(Interlace, 2); // MFVideoInterlace_Progressive
                type.SetUINT64(Size, Pair(width, height));
                type.SetUINT64(Rate, Pair(schedule.Fps, 1));
                type.SetUINT64(Aspect, Pair(1, 1));
                if(output)
                {
                    type.SetUINT32(Bitrate, (int)Math.Clamp((long)width * height * schedule.Fps / 4, 2_000_000, 100_000_000));
                    _writer.AddStream(type, out _stream);
                }
                else _writer.SetInputMediaType(_stream, type, 0);
            }
            finally { Marshal.ReleaseComObject(type); }
        }
    }

    private static long Pair(int a, int b) => ((long)a << 32) | (uint)b;

    public void Write(int index, VideoFrame frame)
    {
        if(index != _next || index >= _schedule.Count) throw new InvalidOperationException(I18n.T("render.order"));
        if(frame.Width != _width || frame.Height != _height) throw new InvalidOperationException(I18n.T("render.format"));
        int row = checked(_width * 4), size = checked(row * _height);
        MFCreateMemoryBuffer(size, out var buffer);
        try
        {
            buffer.Lock(out var data, 0, 0);
            try
            {
                // MFVideoFormat_RGB32 is bottom-up BGRX by default. D3D rows can contain padding.
                for(int y = 0; y < _height; y++)
                    Marshal.Copy(frame.Pixels, y * frame.Pitch, data + (_height - y - 1) * row, row);
            }
            finally { buffer.Unlock(); }
            buffer.SetCurrentLength(size);
            MFCreateSample(out var sample);
            try
            {
                sample.AddBuffer(buffer);
                long start = _schedule.Timestamp(index);
                sample.SetSampleTime(start);
                sample.SetSampleDuration(_schedule.Timestamp(index + 1) - start);
                _writer.WriteSample(_stream, sample);
                _next++;
            }
            finally { Marshal.ReleaseComObject(sample); }
        }
        finally { Marshal.ReleaseComObject(buffer); }
    }

    public void Finish()
    {
        if(_next != _schedule.Count) throw new InvalidOperationException(I18n.T("render.order"));
        _writer.FinalizeWriting();
    }

    public void Dispose()
    {
        try { if(_writer != null) Marshal.ReleaseComObject(_writer); }
        finally { MFShutdown(); }
    }

    [DllImport("mfplat.dll", PreserveSig = false)] private static extern void MFStartup(int version, int flags);
    [DllImport("mfplat.dll", PreserveSig = false)] private static extern void MFShutdown();
    [DllImport("mfplat.dll", PreserveSig = false)] private static extern void MFCreateMediaType(out IMediaType type);
    [DllImport("mfplat.dll", PreserveSig = false)] private static extern void MFCreateMemoryBuffer(int size, out IBuffer buffer);
    [DllImport("mfplat.dll", PreserveSig = false)] private static extern void MFCreateSample(out ISample sample);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void MFCreateSinkWriterFromURL(string path, nint stream, nint attributes, out ISinkWriter writer);

    // Minimal Win32 COM declarations. Unused slots retain the SDK order (mfobjects.h, mfreadwrite.h).
    [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISinkWriter
    {
        void AddStream(IMediaType type, out int index);
        void SetInputMediaType(int index, IMediaType type, nint attributes);
        void BeginWriting();
        void WriteSample(int index, ISample sample);
        void SendStreamTick(); void PlaceMarker(); void NotifyEndOfSegment(); void Flush();
        void FinalizeWriting();
    }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBuffer
    {
        void Lock(out nint data, nint max, nint current);
        void Unlock(); void GetCurrentLength();
        void SetCurrentLength(int length);
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMediaType
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare(); void GetUINT32(); void GetUINT64();
        void GetDouble(); void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString();
        void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        void SetUINT32(in Guid key, int value);
        void SetUINT64(in Guid key, long value);
        void SetDouble();
        void SetGUID(in Guid key, in Guid value);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISample
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare(); void GetUINT32(); void GetUINT64();
        void GetDouble(); void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString();
        void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        void SetUINT32(); void SetUINT64(); void SetDouble(); void SetGUID(); void SetString(); void SetBlob(); void SetUnknown();
        void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime();
        void SetSampleTime(long ticks);
        void GetSampleDuration();
        void SetSampleDuration(long ticks);
        void GetBufferCount(); void GetBufferByIndex(); void ConvertToContiguousBuffer();
        void AddBuffer(IBuffer buffer);
    }
}

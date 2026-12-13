using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using XcpCam.Core;
using XcpCam.Rendering;

namespace XcpCam.Tests;

// Standalone D3D11 WARP test. No game, injected plugins or physical GPU required.
internal static unsafe class Program
{
    private static void Expect(bool condition, string reason)
    {
        if(!condition) throw new InvalidOperationException(reason);
    }

    private static void Main(string[] args)
    {
        using var device = default(ComPtr<ID3D11Device>);
        using var context = default(ComPtr<ID3D11DeviceContext>);
        Marshal.ThrowExceptionForHR(DirectX.D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP,
            default, 0, null, 0, 7, device.GetAddressOf(), null, context.GetAddressOf()));
        Run(device.Get(), context.Get(), 318, 180, DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM, null);
        Run(device.Get(), context.Get(), 1920, 1080, DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM,
            args.Length == 1 ? Path.GetFullPath(args[0]) : null);
    }

    private static void Run(ID3D11Device* device, ID3D11DeviceContext* context, int width, int height, DXGI_FORMAT format, string? path)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width, Height = (uint)height, Format = format, MipLevels = 1, ArraySize = 1,
            SampleDesc = new(1, 0), Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET,
        };
        using var input = default(ComPtr<ID3D11Texture2D>);
        Marshal.ThrowExceptionForHR(device->CreateTexture2D(&desc, null, input.GetAddressOf()));
        bool tenBit = format == DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM;
        var pixels = new uint[width * height];
        var schedule = new RenderSchedule(0, tenBit ? 600 : 60, 60, 60, tenBit ? 2 : 4);
        var cursor = new RenderCursor(schedule);
        using var output = path == null ? null : new VideoOutput(path, schedule);
        using var reader = new D3D11Readback();
        using var process = Process.GetCurrentProcess();
        long warmBytes = 0;
        int polls = 0;
        byte[]? first = null;
        var elapsed = Stopwatch.StartNew();
        while(!cursor.Done)
        {
            int number = cursor.Written;
            cursor.Observe(cursor.ExpectedDelta);
            if(!cursor.WaitingForImage) continue;
            Expect(cursor.Step == number * schedule.StepsPerFrame, "intermediate simulation step reached GPU");
            uint color = tenBit ? (number < 300 ? 0xc00003ffu : 0xfff00000u) : 0xff0000ffu;
            // Binary frame ID in the top half, a hard cut in the lower half.
            for(int x = 0; x < width; x++)
                pixels[x] = ((number >> (x * 10 / width)) & 1) != 0 ? 0xffffffff : 0xc0000000;
            for(int y = 1; y < height / 2; y++) Array.Copy(pixels, 0, pixels, y * width, width);
            Array.Fill(pixels, color, pixels.Length / 2, pixels.Length / 2);
            fixed(uint* src = pixels)
                context->UpdateSubresource((ID3D11Resource*)input.Get(), 0, null, src, (uint)width * 4, 0);
            reader.Submit(input.Get());
            Expect(reader.Pending && cursor.WaitingForImage, "copy must be asynchronous");
            if(number == 0)
            {
                bool rejected = false;
                try { reader.Submit(input.Get()); } catch(InvalidOperationException) { rejected = true; }
                Expect(rejected, "duplicate submission");
            }
            // The test device has no Present. Explicitly submit its command queue here only.
            context->Flush();
            if(number == 25 || number == 300)
            {
                Thread.Sleep(number == 25 ? 100 : 3000);
                cursor.Observe(0);
                Expect(cursor.Written == number && reader.Pending, "stall advanced clock");
            }
            long deadline = Environment.TickCount64 + 5000;
            VideoFrame? frame;
            while((frame = reader.Poll()) == null)
            {
                Expect(Environment.TickCount64 < deadline && cursor.ExpectedDelta == 0, "GPU wait");
                cursor.Observe(0);
                polls++;
                Thread.Sleep(1);
            }
            first ??= frame.Pixels;
            Expect(!reader.Pending && ReferenceEquals(first, frame.Pixels), "readback must reuse the same buffer");
            Expect(frame.Pitch == width * 4 && frame.Width == width && frame.Height == height, "row packing");
            for(int bit = 0; bit < 10; bit++)
                Expect(frame.Pixels[4 * ((2 * bit + 1) * width / 20)] == (((number >> bit) & 1) * 255), "wrong frame");
            bool red = tenBit && number < 300;
            Expect(frame.Pixels[^4] == (red ? 0 : 255) && frame.Pixels[^2] == (red ? 255 : 0), "channel order");
            if(output != null)
            {
                output.Submit(number, frame);
                Expect(SpinWait.SpinUntil(() => output.Finished || output.Written == number + 1, 5000), "encoder timeout");
            }
            cursor.Commit(number);
            if(number == 100) { process.Refresh(); warmBytes = process.PrivateMemorySize64; }
        }
        if(output != null)
        {
            Expect(SpinWait.SpinUntil(() => output.Finished, 10000), "finalize timeout");
            output.Publish();
        }
        process.Refresh();
        long growth = warmBytes == 0 ? 0 : (process.PrivateMemorySize64 - warmBytes) / (1024 * 1024);
        Console.WriteLine($"PASS {width}x{height} DXGI {(int)format}, {cursor.Written} frames, {polls} pending polls, {elapsed.Elapsed.TotalSeconds:F2}s, private growth since F100 {growth} MiB");
        desc.Width -= 2;
        using var resized = default(ComPtr<ID3D11Texture2D>);
        Marshal.ThrowExceptionForHR(device->CreateTexture2D(&desc, null, resized.GetAddressOf()));
        bool refused = false;
        try { reader.Submit(resized.Get()); } catch(InvalidOperationException) { refused = true; }
        Expect(refused && !reader.Pending, "resize accepted");
        reader.Submit(input.Get());
        reader.Dispose();
        Expect(!reader.Pending, "cancellation did not reset pending state");
        try { reader.Poll(); throw new Exception("poll after dispose"); } catch(ObjectDisposedException) { }
        Console.WriteLine("PASS resize rejection and cancellation with outstanding GPU copy");
    }
}

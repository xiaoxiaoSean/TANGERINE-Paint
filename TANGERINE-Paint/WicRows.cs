using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace TANGERINE_Paint;

// WIC frame encoder in no-cache mode. Only a bounded batch of scanlines is passed at a time.
internal static unsafe class WicRows
{
    private static readonly Guid FactoryClass = new("CACAF262-9370-4615-A13B-9F5539DA4C0A");
    private static readonly Guid FactoryInterface = new("EC5EC8A9-C395-4314-9C77-54D7A935FF70");
    private static readonly Guid Bgr24 = new("6FDDC324-4E03-4BFE-B185-3D77768DC90C");
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid cls, nint outer, uint context, in Guid iid, out nint obj);
    private static nint Method(nint obj, int i) => (*(nint**)obj)[i];
    private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

    public static void Encode(Stream output, PaintImage image, ExportOptions options, CancellationToken ct, Action<long, long?>? progress)
    {
        Guid container = options.Format switch
        {
            ExportFormat.Png => new("1B7CFAF4-713F-473C-BBCD-6137425FAEAF"),
            ExportFormat.Jpeg => new("19E4A5AA-5662-4FC5-A0C0-1758028E1057"),
            ExportFormat.Tiff => new("163BCC30-E2E9-4F0B-961D-A3E9FDB788A3"),
            ExportFormat.Bmp => new("0AF1D87E-FCFE-4188-BDEB-A7906471CBE3"),
            _ => throw new ArgumentOutOfRangeException(nameof(options))
        };
        int init = CoInitializeEx(0, 0); if (init != unchecked((int)0x80010106)) Check(init);
        nint factory = 0, encoder = 0, frame = 0, bag = 0, stream = 0;
        try
        {
            Check(CoCreateInstance(FactoryClass, 0, 1, FactoryInterface, out factory));
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, nint*, int>)Method(factory, 8))(factory, &container, null, &encoder));
            stream = Marshal.GetComInterfaceForObject(new WriterStream(output), typeof(IStream));
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int, int>)Method(encoder, 3))(encoder, stream, 2));
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, nint*, int>)Method(encoder, 10))(encoder, &frame, &bag));
            if (options.Format == ExportFormat.Jpeg) Property(bag, "ImageQuality", 4, BitConverter.SingleToInt32Bits(options.Quality / 100f));
            if (options.Format == ExportFormat.Tiff) Property(bag, "TiffCompressionMethod", 17, options.Compression == TiffCompression.Lzw ? 4 : 1);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Method(frame, 3))(frame, bag));
            Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Method(frame, 4))(frame, (uint)options.Width, (uint)options.Height));
            Check(((delegate* unmanaged[Stdcall]<nint, double, double, int>)Method(frame, 5))(frame, options.Dpi, options.Dpi));
            Guid format = Bgr24;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)Method(frame, 6))(frame, &format));
            if (format != Bgr24) throw new IOException(LanguageManager.Get("WicNoRgb"));
            int stride = checked(options.Width * 3), batch = Math.Clamp(512 * 1024 / stride, 1, 32);
            byte[] bytes = new byte[checked(stride * batch)]; int[] row = new int[options.Width];
            var crop = new Crop(0, 0, image.Width, image.Height);
            for (int y = 0; y < options.Height;)
            {
                ct.ThrowIfCancellationRequested(); int n = Math.Min(batch, options.Height - y);
                for (int j = 0; j < n; ++j)
                {
                    image.ResampleRow(crop, y + j, options.Width, options.Height, row);
                    for (int x = 0, p = j * stride; x < row.Length; ++x) { int v = row[x]; bytes[p++] = (byte)v; bytes[p++] = (byte)(v >> 8); bytes[p++] = (byte)(v >> 16); }
                }
                fixed (byte* buffer = bytes) Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, byte*, int>)Method(frame, 10))(frame, (uint)n, (uint)stride, (uint)(stride * n), buffer));
                y += n; progress?.Invoke(y, options.Height);
            }
            ct.ThrowIfCancellationRequested();
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Method(frame, 12))(frame));
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Method(encoder, 11))(encoder));
        }
        catch (COMException ex) { throw new IOException(LanguageManager.Format("WicEncodeFailed", ex.HResult), ex); }
        finally
        {
            foreach (nint obj in new[] { bag, frame, encoder, stream, factory }) if (obj != 0) Marshal.Release(obj);
            if (init >= 0) CoUninitialize();
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct PropertyBag { public uint Type; public ushort Vt, Clipboard; public uint Hint; public char* Name; public Guid Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] private struct Variant { [FieldOffset(0)] public ushort Vt; [FieldOffset(8)] public int Data; }
    private static void Property(nint bag, string name, ushort vt, int data)
    {
        fixed (char* p = name)
        {
            PropertyBag prop = new() { Name = p }; Variant value = new() { Vt = vt, Data = data };
            Check(((delegate* unmanaged[Stdcall]<nint, uint, PropertyBag*, Variant*, int>)Method(bag, 4))(bag, 1, &prop, &value));
        }
    }
    [ComVisible(true)]
    private sealed class WriterStream(Stream stream) : IStream
    {
        public void Read(byte[] pv, int cb, nint count) { int n = stream.Read(pv, 0, cb); if (count != 0) Marshal.WriteInt32(count, n); }
        public void Write(byte[] pv, int cb, nint count) { stream.Write(pv, 0, cb); if (count != 0) Marshal.WriteInt32(count, cb); }
        public void Seek(long move, int origin, nint position) { long p = stream.Seek(move, (SeekOrigin)origin); if (position != 0) Marshal.WriteInt64(position, p); }
        public void SetSize(long size) => stream.SetLength(size);
        public void Commit(int flags) => stream.Flush();
        public void Stat(out STATSTG stat, int flags) => stat = new() { type = 2, cbSize = stream.Length, grfMode = 2 };
        public void CopyTo(IStream target, long bytes, nint bytesRead, nint bytesWritten) => throw new NotSupportedException();
        public void Revert() => throw new NotSupportedException();
        public void LockRegion(long offset, long bytes, int kind) => throw new NotSupportedException();
        public void UnlockRegion(long offset, long bytes, int kind) => throw new NotSupportedException();
        public void Clone(out IStream copy) => throw new NotSupportedException();
    }
}

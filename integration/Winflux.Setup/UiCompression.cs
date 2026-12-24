using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Winflux.Setup
{
    // ZIP supplies the inventory. Its stored members contain consecutive Windows LZMS
    // buffers, each prefixed with its little-endian encoded length. Bound both sides
    // of each operation independently of the size of Chromium or an archive header.
    public sealed class UiCompression
    {
        const uint Lzms = 5;
        internal const int Block = 48 * 1024 * 1024;
        readonly byte[] plain = new byte[Block];
        readonly byte[] packed = new byte[Block + 8192];
        long remaining = 768L * 1024 * 1024;

#if !WINFLUX_SETUP || WINFLUX_PACKAGE_TEST
        // Build/test only. No compressor, CLI tool or additional runtime is deployed.
        [DllImport("cabinet.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool CreateCompressor(uint algorithm, IntPtr allocation, out IntPtr handle);
        [DllImport("cabinet.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetCompressorInformation(IntPtr handle, int info, ref uint value, UIntPtr size);
        [DllImport("cabinet.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool Compress(IntPtr handle, byte[] input, UIntPtr size, [Out] byte[] output, UIntPtr capacity, out UIntPtr written);
        [DllImport("cabinet.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool CloseCompressor(IntPtr handle);

        public void Pack(Stream input, Stream output)
        {
            IntPtr handle;
            if (!CreateCompressor(Lzms, IntPtr.Zero, out handle)) throw new IOException("Cannot initialize LZMS.");
            try
            {
                uint blockSize = Block;
                if (!SetCompressorInformation(handle, 1, ref blockSize, (UIntPtr)sizeof(uint)))
                    throw new IOException("Cannot set LZMS block size.");
                long left = input.Length;
                if (left <= 0 || left > remaining) throw new InvalidDataException();
                remaining -= left;
                while (left != 0)
                {
                    int count = (int)Math.Min(left, Block);
                    Fill(input, plain, count);
                    UIntPtr length;
                    if (!Compress(handle, plain, (UIntPtr)count, packed, (UIntPtr)packed.Length, out length))
                        throw new IOException("Cannot compress UI block.");
                    int bytes = checked((int)length.ToUInt64());
                    output.Write(BitConverter.GetBytes(bytes), 0, 4);
                    output.Write(packed, 0, bytes);
                    left -= count;
                }
            }
            finally { CloseCompressor(handle); }
        }
#endif

        [DllImport("cabinet.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool CreateDecompressor(uint algorithm, IntPtr allocation, out IntPtr handle);
        [DllImport("cabinet.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool Decompress(IntPtr handle, byte[] input, UIntPtr size, [Out] byte[] output, UIntPtr capacity, out UIntPtr written);
        [DllImport("cabinet.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool CloseDecompressor(IntPtr handle);

        internal void Unpack(Stream input, long length, Stream output)
        {
            IntPtr handle;
            if (!CreateDecompressor(Lzms, IntPtr.Zero, out handle)) throw new InvalidDataException();
            try
            {
                do
                {
                    if (length <= 4) throw new InvalidDataException();
                    Fill(input, packed, 4);
                    int bytes = BitConverter.ToInt32(packed, 0);
                    length -= 4;
                    if (bytes <= 0 || bytes > packed.Length || bytes > length) throw new InvalidDataException();
                    Fill(input, packed, bytes);
                    length -= bytes;
                    UIntPtr size;
                    if (!Decompress(handle, packed, (UIntPtr)bytes, plain, (UIntPtr)plain.Length, out size))
                        throw new InvalidDataException();
                    int count = checked((int)size.ToUInt64());
                    if (count <= 0 || count > remaining || (length > 0 && count != Block))
                        throw new InvalidDataException();
                    remaining -= count;
                    output.Write(plain, 0, count);
                } while (length != 0);
                if (input.ReadByte() != -1) throw new InvalidDataException();
            }
            finally { CloseDecompressor(handle); }
        }

        static void Fill(Stream input, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = input.Read(buffer, offset, count - offset);
                if (n == 0) throw new InvalidDataException();
                offset += n;
            }
        }
    }
}

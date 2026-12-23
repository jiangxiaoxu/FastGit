using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastGit.Tests
{
    public static class LfsCowBlocks
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandleEx(
            SafeFileHandle file, int info, [Out] byte[] id, int size);

        [DllImport("kernel32.dll", SetLastError = true,
            CharSet = CharSet.Unicode)]
        static extern bool GetDiskFreeSpace(string root, out uint sectors,
            out uint sectorBytes, out uint free, out uint total);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle file,
            uint code, ref long start, int size, [Out] byte[] data,
            int capacity, out int returned, IntPtr overlapped);

        public static byte[] FileId(FileStream file)
        {
            const int FileIdInfo = 18;
            var id = new byte[24]; // Volume serial and 128-bit file ID.
            if (!GetFileInformationByHandleEx(file.SafeFileHandle,
                FileIdInfo, id, id.Length))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return id;
        }

        // ReFS can report holes for dirty data even after close.
        // Flush only our disposable fixtures before inspecting their LCNs.
        static void Flush(string path)
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Write,
                FileShare.Read);
            file.Flush(true);
        }

        // One slot per cluster in the fixed, dense fixture including EOF.
        static long[] Blocks(FileStream file, int cluster)
        {
            const uint GetRetrievalPointers = 0x90073;
            int length = checked((int)file.Length);
            var blocks = new long[(length + cluster - 1) / cluster];
            var data = new byte[16 + 16 * blocks.Length];
            long start = 0;
            if (!DeviceIoControl(file.SafeFileHandle, GetRetrievalPointers,
                ref start, 8, data, data.Length, out int bytes, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            int count = BitConverter.ToInt32(data, 0);
            long vcn = BitConverter.ToInt64(data, 8);
            if (bytes < 16 || count > (bytes - 16) / 16 || vcn != 0)
                throw new InvalidDataException("Invalid extent header");
            for (int i = 0; i < count && vcn < blocks.Length; i++)
            {
                long next = BitConverter.ToInt64(data, 16 + 16 * i);
                long lcn = BitConverter.ToInt64(data, 24 + 16 * i);
                if (next <= vcn || lcn < 0)
                    throw new InvalidDataException("Hole in dense LFS fixture");
                for (; vcn < next && vcn < blocks.Length; vcn++)
                    blocks[vcn] = lcn++;
            }
            if (vcn != blocks.Length)
                throw new InvalidDataException("Incomplete extent map");
            return blocks;
        }

        public static int ClusterSize(string path)
        {
            if (!GetDiskFreeSpace(Path.GetPathRoot(path), out uint sectors,
                out uint size, out _, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return checked((int)(sectors * size));
        }

        public static int SharedBytes(string work, string media, int cluster)
        {
            Flush(work);
            Flush(media);
            using var a = File.OpenRead(work);
            using var b = File.OpenRead(media);
            byte[] x = FileId(a), y = FileId(b);
            if (BitConverter.ToUInt64(x, 0) != BitConverter.ToUInt64(y, 0)
                || x.SequenceEqual(y) || a.Length != b.Length)
                throw new IOException("Expected distinct files on one volume");

            // Inline data can return ERROR_HANDLE_EOF. There is no complete
            // cluster to count, even if ReFS accepted the clone request.
            if (a.Length < cluster)
                return 0;

            long[] left = Blocks(a, cluster), right = Blocks(b, cluster);

            // Count only complete, distinct data clusters at matching offsets.
            var shared = new HashSet<long>();
            int whole = checked((int)(a.Length / cluster));
            for (int i = 0; i < whole; i++)
                if (left[i] == right[i])
                    shared.Add(left[i]);
            return shared.Count * cluster;
        }
    }
}

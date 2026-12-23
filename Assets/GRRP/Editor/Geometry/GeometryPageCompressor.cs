using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace GRRP.Editor
{
    // Rewrites a cooked geometry file with deflate-compressed pages. PageEntry.reserved holds the
    // uncompressed size of a compressed page; zero marks a page stored as is.
    static class GeometryPageCompressor
    {
        const double kMinSaving = 0.08;
        const int kAlignment = 4096;
        const int kEntrySize = 24;

        public static long Compress(string path)
        {
            byte[] file = File.ReadAllBytes(path);
            int pagesOffset = Marshal.OffsetOf<GeometryFileHeader>(nameof(GeometryFileHeader.pagesOffset)).ToInt32();
            int pageCountOffset = Marshal.OffsetOf<GeometryFileHeader>(nameof(GeometryFileHeader.pageCount)).ToInt32();
            int dataOffsetOffset = Marshal.OffsetOf<GeometryFileHeader>(nameof(GeometryFileHeader.dataOffset)).ToInt32();
            int fileSizeOffset = Marshal.OffsetOf<GeometryFileHeader>(nameof(GeometryFileHeader.fileSize)).ToInt32();
            long tableOffset = (long)BitConverter.ToUInt64(file, pagesOffset);
            int pageCount = (int)BitConverter.ToUInt32(file, pageCountOffset);
            long dataOffset = (long)BitConverter.ToUInt64(file, dataOffsetOffset);
            for (int i = 0; i < pageCount; i++)
                if (BitConverter.ToUInt32(file, (int)tableOffset + i * kEntrySize + 20) != 0)
                    return 0;

            string temp = path + ".tmp";
            long saved = 0;
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                output.Write(file, 0, (int)dataOffset);
                long cursor = dataOffset;
                for (int i = 0; i < pageCount; i++)
                {
                    int entry = (int)tableOffset + i * kEntrySize;
                    long offset = (long)BitConverter.ToUInt64(file, entry);
                    int size = (int)BitConverter.ToUInt32(file, entry + 8);

                    byte[] packed = Deflate(file, (int)offset, size);
                    bool compress = packed.Length <= size * (1.0 - kMinSaving);
                    int stored = compress ? packed.Length : size;
                    if (compress)
                        output.Write(packed, 0, packed.Length);
                    else
                        output.Write(file, (int)offset, size);
                    long next = (cursor + stored + kAlignment - 1) / kAlignment * kAlignment;
                    output.Write(new byte[next - cursor - stored], 0, (int)(next - cursor - stored));

                    WriteUInt64(output, entry, (ulong)cursor);
                    WriteUInt32(output, entry + 8, (uint)stored);
                    WriteUInt32(output, entry + 20, compress ? (uint)size : 0u);
                    saved += size - stored;
                    cursor = next;
                }
                WriteUInt64(output, fileSizeOffset, (ulong)cursor);
            }
            File.Copy(temp, path, true);
            File.Delete(temp);
            return saved;
        }

        static byte[] Deflate(byte[] data, int offset, int size)
        {
            using var memory = new MemoryStream(size);
            using (var deflate = new DeflateStream(memory, CompressionLevel.Optimal, true))
                deflate.Write(data, offset, size);
            return memory.ToArray();
        }

        static void WriteUInt64(FileStream stream, long at, ulong value)
        {
            long position = stream.Position;
            stream.Position = at;
            stream.Write(BitConverter.GetBytes(value), 0, 8);
            stream.Position = position;
        }

        static void WriteUInt32(FileStream stream, long at, uint value)
        {
            long position = stream.Position;
            stream.Position = at;
            stream.Write(BitConverter.GetBytes(value), 0, 4);
            stream.Position = position;
        }
    }
}

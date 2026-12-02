using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace SharpMSSQL
{
    /// <summary>
    /// 手刻的最小 ZIP 寫入器 — 支援:
    ///   1. 無密碼 (deflate 壓縮)
    ///   2. 傳統 PKZIP (ZipCrypto) 加密 — 弱但通用,7-Zip / WinRAR /
    ///      Windows Explorer 都能解
    ///
    /// 不用外部套件,SharpMSSQL.exe 維持單檔部署。
    /// </summary>
    public static class ZipHelper
    {
        /// <summary>
        /// 把 sourceFile 封成 zipPath。password 非空字串就加密。
        /// </summary>
        public static void ZipFile(string sourceFile, string zipPath, string password)
        {
            byte[] uncompressed = File.ReadAllBytes(sourceFile);
            uint crc = Crc32Table.Crc32(uncompressed);

            // 用 raw deflate 壓縮 (zip 要求 raw deflate,不是 zlib wrapped)
            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, true))
                    ds.Write(uncompressed, 0, uncompressed.Length);
                compressed = ms.ToArray();
            }

            string filename = Path.GetFileName(sourceFile);
            byte[] filenameBytes = Encoding.UTF8.GetBytes(filename);

            bool encrypt = !string.IsNullOrEmpty(password);
            byte[] encHeader = null;
            byte[] fileData = compressed;

            if (encrypt)
            {
                // 12 byte 加密 header,最後 byte = CRC32 的 high byte,
                // 解壓時用來快速判斷密碼對不對 (錯了 header 解出來不對會直接失敗)
                var rng = new Random();
                var hdr = new byte[12];
                rng.NextBytes(hdr);
                hdr[11] = (byte)(crc >> 24);

                var zc = new ZipCrypto(password);
                encHeader = new byte[12];
                for (int k = 0; k < 12; k++) encHeader[k] = zc.EncryptByte(hdr[k]);

                fileData = new byte[compressed.Length];
                for (int k = 0; k < compressed.Length; k++)
                    fileData[k] = zc.EncryptByte(compressed[k]);
            }

            uint compressedSize =
                (uint)((encHeader == null ? 0 : encHeader.Length) + fileData.Length);
            uint uncompressedSize = (uint)uncompressed.Length;

            // DOS date/time (ZIP 的歷史包袱:1980 起算)
            DateTime now = DateTime.Now;
            int yearOffset = now.Year - 1980; if (yearOffset < 0) yearOffset = 0;
            ushort dosTime = (ushort)((now.Hour << 11) | (now.Minute << 5) | (now.Second / 2));
            ushort dosDate = (ushort)((yearOffset << 9) | (now.Month << 5) | now.Day);

            // Bit 0 = encrypted, Bit 11 = UTF-8 filename
            ushort flags = 0x0800;
            if (encrypt) flags |= 0x0001;
            ushort method = 8; // deflate

            using (var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs))
            {
                uint localHeaderOffset = (uint)fs.Position;

                // --- Local File Header ---
                bw.Write((uint)0x04034b50);   // "PK\x03\x04"
                bw.Write((ushort)20);          // version needed to extract
                bw.Write(flags);
                bw.Write(method);
                bw.Write(dosTime);
                bw.Write(dosDate);
                bw.Write(crc);
                bw.Write(compressedSize);
                bw.Write(uncompressedSize);
                bw.Write((ushort)filenameBytes.Length);
                bw.Write((ushort)0);           // extra field length
                bw.Write(filenameBytes);
                if (encHeader != null) bw.Write(encHeader);
                bw.Write(fileData);

                // --- Central Directory File Header ---
                uint cdOffset = (uint)fs.Position;
                bw.Write((uint)0x02014b50);   // "PK\x01\x02"
                bw.Write((ushort)20);          // version made by (MS-DOS / FAT)
                bw.Write((ushort)20);          // version needed to extract
                bw.Write(flags);
                bw.Write(method);
                bw.Write(dosTime);
                bw.Write(dosDate);
                bw.Write(crc);
                bw.Write(compressedSize);
                bw.Write(uncompressedSize);
                bw.Write((ushort)filenameBytes.Length);
                bw.Write((ushort)0);           // extra field length
                bw.Write((ushort)0);           // comment length
                bw.Write((ushort)0);           // disk number start
                bw.Write((ushort)0);           // internal file attrs
                bw.Write((uint)0);             // external file attrs
                bw.Write(localHeaderOffset);
                bw.Write(filenameBytes);
                uint cdSize = (uint)fs.Position - cdOffset;

                // --- End of Central Directory Record ---
                bw.Write((uint)0x06054b50);   // "PK\x05\x06"
                bw.Write((ushort)0);           // this disk number
                bw.Write((ushort)0);           // disk with central dir
                bw.Write((ushort)1);           // entries on this disk
                bw.Write((ushort)1);           // total entries
                bw.Write(cdSize);
                bw.Write(cdOffset);
                bw.Write((ushort)0);           // zip file comment length
            }
        }
    }

    // ---------- CRC-32 (IEEE 802.3 polynomial, reversed) ----------
    internal static class Crc32Table
    {
        static readonly uint[] _table = Build();

        static uint[] Build()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int j = 0; j < 8; j++)
                    c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
                t[i] = c;
            }
            return t;
        }

        public static uint Crc32(byte[] data)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < data.Length; i++)
                crc = (crc >> 8) ^ _table[(crc ^ data[i]) & 0xFF];
            return ~crc;
        }

        /// <summary>Single-byte CRC update — ZipCrypto 的 key update 也用這個</summary>
        public static uint UpdateCrc(uint crc, byte b)
        {
            return (crc >> 8) ^ _table[(crc ^ b) & 0xFF];
        }
    }

    // ---------- Traditional PKZIP (ZipCrypto) ----------
    // APPNOTE.TXT 6.3.9 section 6:
    //   key(0) = 305419896, key(1) = 591751049, key(2) = 878082192
    //   update_keys(c):
    //     key(0) = crc32(key(0), c)
    //     key(1) = key(1) + (key(0) & 0xff)
    //     key(1) = key(1) * 134775813 + 1
    //     key(2) = crc32(key(2), high_byte(key(1)))
    //   decrypt_byte():
    //     temp = (key(2) | 2) & 0xffff
    //     return ((temp * (temp ^ 1)) >> 8) & 0xff
    //   encrypt(plain):
    //     stream = decrypt_byte()
    //     update_keys(plain)       # 注意:用 plain 不是 cipher 更新
    //     cipher = stream ^ plain
    internal class ZipCrypto
    {
        uint _k0 = 305419896;
        uint _k1 = 591751049;
        uint _k2 = 878082192;

        public ZipCrypto(string password)
        {
            foreach (char c in password) UpdateKeys((byte)c);
        }

        void UpdateKeys(byte b)
        {
            _k0 = Crc32Table.UpdateCrc(_k0, b);
            _k1 = _k1 + (_k0 & 0xFFu);
            _k1 = _k1 * 134775813u + 1u;
            _k2 = Crc32Table.UpdateCrc(_k2, (byte)(_k1 >> 24));
        }

        byte DecryptByte()
        {
            uint temp = (_k2 | 2u) & 0xFFFFu;
            return (byte)((temp * (temp ^ 1u)) >> 8);
        }

        public byte EncryptByte(byte plain)
        {
            byte stream = DecryptByte();
            UpdateKeys(plain);
            return (byte)(plain ^ stream);
        }
    }
}

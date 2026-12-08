using System.Buffers.Binary;
using System.Text;

namespace TundraDrive.Core.VirtualDrive;

public static class FuseOpcodes
{
    public const uint Lookup = 1;
    public const uint Forget = 2;
    public const uint GetAttr = 3;
    public const uint SetAttr = 4;
    public const uint ReadLink = 5;
    public const uint SymLink = 6;
    public const uint MkNod = 8;
    public const uint MkDir = 9;
    public const uint Unlink = 10;
    public const uint RmDir = 11;
    public const uint Rename = 12;
    public const uint Link = 13;
    public const uint Open = 14;
    public const uint Read = 15;
    public const uint Write = 16;
    public const uint StatFs = 17;
    public const uint Release = 18;
    public const uint Fsync = 20;
    public const uint SetXattr = 21;
    public const uint GetXattr = 22;
    public const uint ListXattr = 23;
    public const uint RemoveXattr = 24;
    public const uint Flush = 25;
    public const uint Init = 26;
    public const uint OpenDir = 27;
    public const uint ReadDir = 28;
    public const uint ReleaseDir = 29;
    public const uint FsyncDir = 30;
    public const uint Access = 34;
    public const uint Create = 35;
    public const uint Interrupt = 36;
    public const uint Destroy = 38;
    public const uint BatchForget = 42;
    public const uint ReadDirPlus = 44;
    public const uint Rename2 = 45;
    public const uint Lseek = 46;
}

public static class FuseErrno
{
    public const int EPerm = 1;
    public const int ENoEnt = 2;
    public const int EIo = 5;
    public const int EBadf = 9;
    public const int EAcces = 13;
    public const int EExist = 17;
    public const int ENotDir = 20;
    public const int EIsDir = 21;
    public const int EInval = 22;
    public const int ENoSpc = 28;
    public const int ERofs = 30;
    public const int ENoSys = 38;
    public const int ENotEmpty = 39;
    public const int ENoData = 61;
}

public static class FuseConstants
{
    public const uint KernelMajorVersion = 7;
    public const uint KernelMinorVersion = 23;

    public const uint FlagAsyncRead = 1u << 0;
    public const uint FlagBigWrites = 1u << 5;

    public const uint FOpenDirectIo = 1u << 0;
    public const uint FOpenKeepCache = 1u << 1;

    public const uint ModeIfDir = 0x4000;
    public const uint ModeIfReg = 0x8000;

    public const uint DtDir = 4;
    public const uint DtReg = 8;

    public const uint FAttrMode = 1u << 0;
    public const uint FAttrSize = 1u << 3;
    public const uint FAttrAtime = 1u << 4;
    public const uint FAttrMtime = 1u << 5;
    public const uint FAttrFh = 1u << 6;
    public const uint FAttrAtimeNow = 1u << 7;
    public const uint FAttrMtimeNow = 1u << 8;

    public const uint RenameNoReplace = 1u << 0;

    public const uint OAccMode = 3;
    public const uint ORdOnly = 0;
    public const uint OWrOnly = 1;
    public const uint ORdWr = 2;
    public const uint OTrunc = 512;
    public const uint OAppend = 1024;

    public const int InHeaderSize = 40;
    public const int OutHeaderSize = 16;
    public const int InitOutSize = 64;
    public const int CompatInitOutSize = 24;
    public const int AttrSize = 88;
    public const int EntryOutSize = 128;
    public const int AttrOutSize = 104;
    public const int OpenOutSize = 16;
    public const int WriteOutSize = 8;
    public const int StatFsOutSize = 80;
    public const int DirentHeaderSize = 24;
    public const int CreateOutSize = EntryOutSize + OpenOutSize;
}

public readonly record struct FuseInHeader(
    uint Len,
    uint Opcode,
    ulong Unique,
    ulong NodeId,
    uint Uid,
    uint Gid,
    uint Pid);

public readonly record struct FuseAttr(
    ulong Ino,
    ulong Size,
    uint Mode,
    uint Nlink,
    uint Uid,
    uint Gid,
    long AtimeSeconds,
    uint AtimeNano,
    long MtimeSeconds,
    uint MtimeNano,
    long CtimeSeconds,
    uint CtimeNano,
    uint BlkSize = 4096)
{
    public static FuseAttr FromDateTime(
        ulong ino,
        ulong size,
        bool isDirectory,
        uint permissions,
        uint uid,
        uint gid,
        DateTimeOffset modifiedUtc)
    {
        var typeBit = isDirectory ? FuseConstants.ModeIfDir : FuseConstants.ModeIfReg;
        var mode = typeBit | (permissions & 0x0FFF);
        var secs = Math.Max(0L, modifiedUtc.ToUnixTimeSeconds());
        var nsec = (uint)(Math.Max(0L, modifiedUtc.Ticks % TimeSpan.TicksPerSecond) * 100);
        return new FuseAttr(
            Ino: ino,
            Size: size,
            Mode: mode,
            Nlink: isDirectory ? 2u : 1u,
            Uid: uid,
            Gid: gid,
            AtimeSeconds: secs,
            AtimeNano: nsec,
            MtimeSeconds: secs,
            MtimeNano: nsec,
            CtimeSeconds: secs,
            CtimeNano: nsec);
    }
}

public static class FuseWireProtocol
{
    public static bool TryReadInHeader(ReadOnlySpan<byte> buffer, out FuseInHeader header)
    {
        if (buffer.Length < FuseConstants.InHeaderSize)
        {
            header = default;
            return false;
        }

        header = new FuseInHeader(
            Len: BinaryPrimitives.ReadUInt32LittleEndian(buffer[0..4]),
            Opcode: BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..8]),
            Unique: BinaryPrimitives.ReadUInt64LittleEndian(buffer[8..16]),
            NodeId: BinaryPrimitives.ReadUInt64LittleEndian(buffer[16..24]),
            Uid: BinaryPrimitives.ReadUInt32LittleEndian(buffer[24..28]),
            Gid: BinaryPrimitives.ReadUInt32LittleEndian(buffer[28..32]),
            Pid: BinaryPrimitives.ReadUInt32LittleEndian(buffer[32..36]));
        return true;
    }

    public static void WriteOutHeader(Span<byte> buffer, int totalLength, int error, ulong unique)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[0..4], (uint)totalLength);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[4..8], error);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[8..16], unique);
    }

    public static int WriteErrorReply(Span<byte> buffer, ulong unique, int errnoPositive)
    {
        var negativeErrno = errnoPositive == 0 ? 0 : -Math.Abs(errnoPositive);
        WriteOutHeader(buffer, FuseConstants.OutHeaderSize, negativeErrno, unique);
        return FuseConstants.OutHeaderSize;
    }

    public static int WriteEmptyOkReply(Span<byte> buffer, ulong unique)
    {
        WriteOutHeader(buffer, FuseConstants.OutHeaderSize, 0, unique);
        return FuseConstants.OutHeaderSize;
    }

    public static int WriteInitOut(
        Span<byte> dest,
        uint kernelMajor,
        uint kernelMinor,
        uint maxReadahead,
        uint maxWrite)
    {
        var negotiatedMinor = kernelMajor == FuseConstants.KernelMajorVersion
            ? Math.Min(kernelMinor, FuseConstants.KernelMinorVersion)
            : FuseConstants.KernelMinorVersion;
        var structSize = negotiatedMinor >= 23
            ? FuseConstants.InitOutSize
            : FuseConstants.CompatInitOutSize;

        dest[..structSize].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(dest[0..4], FuseConstants.KernelMajorVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[4..8], negotiatedMinor);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..12], Math.Min(maxReadahead, 128u * 1024u));
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..16], FuseConstants.FlagAsyncRead | FuseConstants.FlagBigWrites);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[16..18], 12);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[18..20], 9);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[20..24], maxWrite);
        if (structSize >= FuseConstants.InitOutSize)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dest[24..28], 1);
        }

        return structSize;
    }

    public static void WriteAttr(Span<byte> dest, in FuseAttr attr)
    {
        dest[..FuseConstants.AttrSize].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(dest[0..8], attr.Ino);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[8..16], attr.Size);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[16..24], (attr.Size + 511UL) / 512UL);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[24..32], (ulong)Math.Max(0L, attr.AtimeSeconds));
        BinaryPrimitives.WriteUInt64LittleEndian(dest[32..40], (ulong)Math.Max(0L, attr.MtimeSeconds));
        BinaryPrimitives.WriteUInt64LittleEndian(dest[40..48], (ulong)Math.Max(0L, attr.CtimeSeconds));
        BinaryPrimitives.WriteUInt32LittleEndian(dest[48..52], attr.AtimeNano);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[52..56], attr.MtimeNano);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[56..60], attr.CtimeNano);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[60..64], attr.Mode);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[64..68], attr.Nlink);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[68..72], attr.Uid);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[72..76], attr.Gid);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[76..80], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[80..84], attr.BlkSize);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[84..88], 0);
    }

    public static int WriteEntryOut(
        Span<byte> dest,
        ulong nodeId,
        ulong generation,
        ulong entryValidSeconds,
        ulong attrValidSeconds,
        in FuseAttr attr)
    {
        dest[..FuseConstants.EntryOutSize].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(dest[0..8], nodeId);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[8..16], generation);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[16..24], entryValidSeconds);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[24..32], attrValidSeconds);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[32..36], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[36..40], 0);
        WriteAttr(dest.Slice(40, FuseConstants.AttrSize), attr);
        return FuseConstants.EntryOutSize;
    }

    public static int WriteAttrOut(Span<byte> dest, ulong attrValidSeconds, in FuseAttr attr)
    {
        dest[..FuseConstants.AttrOutSize].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(dest[0..8], attrValidSeconds);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..12], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..16], 0);
        WriteAttr(dest.Slice(16, FuseConstants.AttrSize), attr);
        return FuseConstants.AttrOutSize;
    }

    public static int WriteOpenOut(Span<byte> dest, ulong fh, uint openFlags)
    {
        dest[..FuseConstants.OpenOutSize].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(dest[0..8], fh);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..12], openFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..16], 0);
        return FuseConstants.OpenOutSize;
    }

    public static int WriteWriteOut(Span<byte> dest, uint bytesWritten)
    {
        dest[..FuseConstants.WriteOutSize].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(dest[0..4], bytesWritten);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[4..8], 0);
        return FuseConstants.WriteOutSize;
    }

    public static int WriteStatFsOut(
        Span<byte> dest,
        ulong totalBlocks,
        ulong freeBlocks,
        ulong availBlocks,
        uint blockSize = 4096)
    {
        dest[..FuseConstants.StatFsOutSize].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(dest[0..8], totalBlocks);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[8..16], freeBlocks);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[16..24], availBlocks);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[24..32], 1_000_000UL);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[32..40], 999_000UL);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[40..44], blockSize);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[44..48], 255);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[48..52], blockSize);
        return FuseConstants.StatFsOutSize;
    }

    public static bool TryAppendDirent(
        Span<byte> dest,
        ref int offset,
        ulong ino,
        ulong nextOffset,
        uint type,
        string name)
    {
        var nameByteCount = Encoding.UTF8.GetByteCount(name);
        var alignedSize = (FuseConstants.DirentHeaderSize + nameByteCount + 7) & ~7;
        if (offset + alignedSize > dest.Length)
        {
            return false;
        }

        var entry = dest.Slice(offset, alignedSize);
        entry.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(entry[0..8], ino);
        BinaryPrimitives.WriteUInt64LittleEndian(entry[8..16], nextOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[16..20], (uint)nameByteCount);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[20..24], type);
        Encoding.UTF8.GetBytes(name, entry.Slice(FuseConstants.DirentHeaderSize, nameByteCount));

        offset += alignedSize;
        return true;
    }

    public static string ReadNullTerminatedUtf8(ReadOnlySpan<byte> data, out int nextOffset)
    {
        var nulIndex = data.IndexOf((byte)0);
        if (nulIndex < 0)
        {
            nextOffset = data.Length;
            return Encoding.UTF8.GetString(data);
        }

        nextOffset = nulIndex + 1;
        return Encoding.UTF8.GetString(data[..nulIndex]);
    }

    public static (uint Major, uint Minor, uint MaxReadahead, uint Flags) ReadInitIn(ReadOnlySpan<byte> body) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]),
         BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]),
         BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]),
         BinaryPrimitives.ReadUInt32LittleEndian(body[12..16]));

    public static (uint Flags, uint OpenFlags) ReadOpenIn(ReadOnlySpan<byte> body) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]),
         body.Length >= 8 ? BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]) : 0u);

    public static (ulong Fh, ulong Offset, uint Size, uint Flags) ReadReadIn(ReadOnlySpan<byte> body) =>
        (BinaryPrimitives.ReadUInt64LittleEndian(body[0..8]),
         BinaryPrimitives.ReadUInt64LittleEndian(body[8..16]),
         BinaryPrimitives.ReadUInt32LittleEndian(body[16..20]),
         body.Length >= 36 ? BinaryPrimitives.ReadUInt32LittleEndian(body[32..36]) : 0u);

    public static (ulong Fh, ulong Offset, uint Size, uint WriteFlags, int DataOffset) ReadWriteIn(ReadOnlySpan<byte> body) =>
        (BinaryPrimitives.ReadUInt64LittleEndian(body[0..8]),
         BinaryPrimitives.ReadUInt64LittleEndian(body[8..16]),
         BinaryPrimitives.ReadUInt32LittleEndian(body[16..20]),
         BinaryPrimitives.ReadUInt32LittleEndian(body[20..24]),
         40);

    public static (uint Flags, uint Mode, uint Umask, string Name) ReadCreateIn(ReadOnlySpan<byte> body)
    {
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        var mode = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
        var umask = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);
        var name = ReadNullTerminatedUtf8(body[16..], out _);
        return (flags, mode, umask, name);
    }

    public static (uint Mode, uint Umask, string Name) ReadMkDirIn(ReadOnlySpan<byte> body)
    {
        var mode = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        var umask = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
        var name = ReadNullTerminatedUtf8(body[8..], out _);
        return (mode, umask, name);
    }

    public static (uint Valid, ulong Fh, ulong Size, uint Mode, long MtimeSeconds) ReadSetAttrIn(ReadOnlySpan<byte> body) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]),
         BinaryPrimitives.ReadUInt64LittleEndian(body[8..16]),
         BinaryPrimitives.ReadUInt64LittleEndian(body[16..24]),
         BinaryPrimitives.ReadUInt32LittleEndian(body[68..72]),
         (long)BinaryPrimitives.ReadUInt64LittleEndian(body[40..48]));

    public static (ulong NewDir, uint Flags, string OldName, string NewName) ReadRenameIn(ReadOnlySpan<byte> body, bool isRename2)
    {
        var newDir = BinaryPrimitives.ReadUInt64LittleEndian(body[0..8]);
        var flags = isRename2 ? BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]) : 0u;
        var nameSpan = body[(isRename2 ? 16 : 8)..];
        var oldName = ReadNullTerminatedUtf8(nameSpan, out var next);
        var newName = ReadNullTerminatedUtf8(nameSpan[next..], out _);
        return (newDir, flags, oldName, newName);
    }

    public static (ulong Fh, uint Flags) ReadReleaseIn(ReadOnlySpan<byte> body) =>
        (BinaryPrimitives.ReadUInt64LittleEndian(body[0..8]),
         body.Length >= 12 ? BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]) : 0u);

    public static ulong ReadFlushHandle(ReadOnlySpan<byte> body) =>
        BinaryPrimitives.ReadUInt64LittleEndian(body[0..8]);
}

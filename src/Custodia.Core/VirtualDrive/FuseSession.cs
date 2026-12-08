using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace TundraDrive.Core.VirtualDrive;

public readonly record struct FuseDirEntry(ulong Ino, uint Type, string Name);

public interface IFuseOperations
{
    ValueTask<(int Error, FuseAttr Attr)> GetAttrAsync(ulong nodeId, ulong fh, CancellationToken cancellationToken);
    ValueTask<(int Error, FuseAttr Attr)> SetAttrAsync(ulong nodeId, uint valid, ulong fh, ulong size, uint mode, long mtimeSeconds, CancellationToken cancellationToken);
    ValueTask<(int Error, ulong NodeId, ulong Generation, FuseAttr Attr)> LookupAsync(ulong parentNodeId, string name, CancellationToken cancellationToken);
    ValueTask<(int Error, ulong Fh, uint OpenFlags)> OpenDirAsync(ulong nodeId, uint flags, CancellationToken cancellationToken);
    ValueTask<(int Error, IReadOnlyList<FuseDirEntry> Entries)> ReadDirAsync(ulong nodeId, ulong fh, CancellationToken cancellationToken);
    ValueTask<int> ReleaseDirAsync(ulong nodeId, ulong fh, CancellationToken cancellationToken);
    ValueTask<(int Error, ulong Fh, uint OpenFlags)> OpenAsync(ulong nodeId, uint flags, CancellationToken cancellationToken);
    ValueTask<(int Error, int BytesRead)> ReadAsync(ulong nodeId, ulong fh, long offset, int size, byte[] destBuffer, int destOffset, CancellationToken cancellationToken);
    ValueTask<(int Error, ulong NodeId, ulong Generation, FuseAttr Attr, ulong Fh, uint OpenFlags)> CreateAsync(ulong parentNodeId, string name, uint mode, uint flags, CancellationToken cancellationToken);
    ValueTask<(int Error, int BytesWritten)> WriteAsync(ulong nodeId, ulong fh, long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);
    ValueTask<int> FlushAsync(ulong nodeId, ulong fh, CancellationToken cancellationToken);
    ValueTask<int> ReleaseAsync(ulong nodeId, ulong fh, uint flags, CancellationToken cancellationToken);
    ValueTask<(int Error, ulong NodeId, ulong Generation, FuseAttr Attr)> MkDirAsync(ulong parentNodeId, string name, uint mode, CancellationToken cancellationToken);
    ValueTask<int> UnlinkAsync(ulong parentNodeId, string name, CancellationToken cancellationToken);
    ValueTask<int> RmDirAsync(ulong parentNodeId, string name, CancellationToken cancellationToken);
    ValueTask<int> RenameAsync(ulong parentNodeId, string oldName, ulong newParentNodeId, string newName, uint flags, CancellationToken cancellationToken);
    ValueTask<(int Error, ulong TotalBlocks, ulong FreeBlocks, ulong AvailBlocks, uint BlockSize)> StatFsAsync(CancellationToken cancellationToken);
    void Forget(ulong nodeId, ulong nlookup);
}

public sealed class FuseSession : IDisposable
{
    private const int ReadBufferSize = 144 * 1024;
    private const uint MaxWriteSize = 128 * 1024;
    private const ulong EntryValidSeconds = 2;
    private const ulong AttrValidSeconds = 2;
    private const int EIntr = 4;
    private const int EBadf = 9;
    private const int ENoDev = 19;
    private const int ENoEnt = 2;

    private readonly string _mountPoint;
    private readonly IFuseOperations _ops;
    private readonly ILogger _logger;
    private readonly Lock _writeLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ManualResetEventSlim _initialized = new(false);

    private int _fuseFd;
    private Thread? _readThread;
    private int _disposed;

    public FuseSession(int fuseFd, string mountPoint, IFuseOperations ops, ILogger logger)
    {
        if (fuseFd < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fuseFd));
        }

        _fuseFd = fuseFd;
        _mountPoint = mountPoint;
        _ops = ops;
        _logger = logger;
    }

    public bool IsInitialized => _initialized.IsSet;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_readThread is not null)
        {
            return;
        }

        _readThread = new Thread(ReadLoop)
        {
            Name = "Custodia-FUSE-ReadLoop",
            IsBackground = true
        };
        _readThread.Start();
    }

    public bool WaitForInit(TimeSpan timeout) => _initialized.Wait(timeout);

    private void ReadLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            var fd = Volatile.Read(ref _fuseFd);
            if (fd < 0)
            {
                break;
            }

            var reqBuffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
            var returnImmediately = true;

            try
            {
                long bytesRead;
                do
                {
                    bytesRead = libc_read(fd, reqBuffer, (nuint)ReadBufferSize);
                }
                while (bytesRead < 0 && Marshal.GetLastPInvokeError() == EIntr && !token.IsCancellationRequested);

                if (bytesRead < 0)
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err == ENoDev || err == EBadf || token.IsCancellationRequested)
                    {
                        break;
                    }

                    _logger.LogDebug("FUSE read error (errno={Errno}).", err);
                    continue;
                }

                if (bytesRead < FuseConstants.InHeaderSize)
                {
                    continue;
                }

                var packetLen = (int)bytesRead;
                if (!FuseWireProtocol.TryReadInHeader(reqBuffer.AsSpan(0, packetLen), out var header))
                {
                    continue;
                }

                if (header.Opcode == FuseOpcodes.Init)
                {
                    HandleInitSync(header, reqBuffer.AsSpan(FuseConstants.InHeaderSize, packetLen - FuseConstants.InHeaderSize));
                    _initialized.Set();
                    continue;
                }

                if (header.Opcode == FuseOpcodes.Destroy)
                {
                    SendEmptyOkReply(header.Unique);
                    break;
                }

                returnImmediately = false;
                _ = Task.Run(() => ProcessPacketAsync(reqBuffer, packetLen, token), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unexpected exception in FUSE read loop.");
            }
            finally
            {
                if (returnImmediately)
                {
                    ArrayPool<byte>.Shared.Return(reqBuffer);
                }
            }
        }
    }

    private void HandleInitSync(FuseInHeader header, ReadOnlySpan<byte> body)
    {
        if (body.Length < 16)
        {
            SendErrorReply(header.Unique, FuseErrno.EInval);
            return;
        }

        var (major, minor, maxReadahead, _) = FuseWireProtocol.ReadInitIn(body);
        var reply = ArrayPool<byte>.Shared.Rent(FuseConstants.OutHeaderSize + FuseConstants.InitOutSize);
        try
        {
            var payloadSize = FuseWireProtocol.WriteInitOut(
                reply.AsSpan(FuseConstants.OutHeaderSize),
                major,
                minor,
                maxReadahead,
                MaxWriteSize);
            var totalLen = FuseConstants.OutHeaderSize + payloadSize;
            FuseWireProtocol.WriteOutHeader(reply.AsSpan(0, FuseConstants.OutHeaderSize), totalLen, 0, header.Unique);
            WriteReply(reply, totalLen);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reply);
        }
    }

    private async Task ProcessPacketAsync(byte[] reqBuffer, int packetLen, CancellationToken cancellationToken)
    {
        try
        {
            if (!FuseWireProtocol.TryReadInHeader(reqBuffer.AsSpan(0, packetLen), out var header))
            {
                return;
            }

            var bodyOffset = FuseConstants.InHeaderSize;
            var bodyLen = Math.Max(0, packetLen - bodyOffset);
            var bodyMem = reqBuffer.AsMemory(bodyOffset, bodyLen);

            switch (header.Opcode)
            {
                case FuseOpcodes.Forget:
                {
                    if (bodyLen >= 8)
                    {
                        var nlookup = BinaryPrimitives.ReadUInt64LittleEndian(bodyMem.Span[0..8]);
                        _ops.Forget(header.NodeId, nlookup);
                    }
                    return;
                }

                case FuseOpcodes.BatchForget:
                {
                    if (bodyLen >= 8)
                    {
                        var count = BinaryPrimitives.ReadUInt32LittleEndian(bodyMem.Span[0..4]);
                        var span = bodyMem.Span[8..];
                        for (uint i = 0; i < count && (i + 1) * 16 <= (uint)span.Length; i++)
                        {
                            var offset = (int)(i * 16);
                            var nodeId = BinaryPrimitives.ReadUInt64LittleEndian(span[offset..(offset + 8)]);
                            var nlookup = BinaryPrimitives.ReadUInt64LittleEndian(span[(offset + 8)..(offset + 16)]);
                            _ops.Forget(nodeId, nlookup);
                        }
                    }
                    return;
                }

                case FuseOpcodes.Interrupt:
                    return;

                case FuseOpcodes.GetAttr:
                {
                    ulong fh = 0;
                    if (bodyLen >= 16)
                    {
                        var flags = BinaryPrimitives.ReadUInt32LittleEndian(bodyMem.Span[0..4]);
                        if ((flags & FuseConstants.FAttrFh) != 0 || flags == 1)
                        {
                            fh = BinaryPrimitives.ReadUInt64LittleEndian(bodyMem.Span[8..16]);
                        }
                    }

                    var (err, attr) = await _ops.GetAttrAsync(header.NodeId, fh, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendAttrOutReply(header.Unique, attr);
                    return;
                }

                case FuseOpcodes.SetAttr:
                {
                    if (bodyLen < 88)
                    {
                        SendErrorReply(header.Unique, FuseErrno.EInval);
                        return;
                    }

                    var (valid, fh, size, mode, mtimeSec) = FuseWireProtocol.ReadSetAttrIn(bodyMem.Span);
                    var (err, attr) = await _ops.SetAttrAsync(header.NodeId, valid, fh, size, mode, mtimeSec, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendAttrOutReply(header.Unique, attr);
                    return;
                }

                case FuseOpcodes.Lookup:
                {
                    var name = FuseWireProtocol.ReadNullTerminatedUtf8(bodyMem.Span, out _);
                    var (err, nodeId, generation, attr) = await _ops.LookupAsync(header.NodeId, name, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendEntryOutReply(header.Unique, nodeId, generation, attr);
                    return;
                }

                case FuseOpcodes.OpenDir:
                {
                    var (flags, _) = bodyLen >= 4 ? FuseWireProtocol.ReadOpenIn(bodyMem.Span) : (0u, 0u);
                    var (err, fh, openFlags) = await _ops.OpenDirAsync(header.NodeId, flags, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendOpenOutReply(header.Unique, fh, openFlags);
                    return;
                }

                case FuseOpcodes.ReadDir:
                {
                    if (bodyLen < 24)
                    {
                        SendErrorReply(header.Unique, FuseErrno.EInval);
                        return;
                    }

                    var (fh, offset, reqSize, _) = FuseWireProtocol.ReadReadIn(bodyMem.Span);
                    var (err, entries) = await _ops.ReadDirAsync(header.NodeId, fh, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    var maxPayload = (int)Math.Clamp(reqSize, 1024u, 256u * 1024u);
                    var reply = ArrayPool<byte>.Shared.Rent(FuseConstants.OutHeaderSize + maxPayload);
                    try
                    {
                        var payloadSpan = reply.AsSpan(FuseConstants.OutHeaderSize, maxPayload);
                        var written = 0;
                        var startIdx = (int)Math.Min((ulong)entries.Count, offset);
                        for (var i = startIdx; i < entries.Count; i++)
                        {
                            var entry = entries[i];
                            if (!FuseWireProtocol.TryAppendDirent(payloadSpan, ref written, entry.Ino, (ulong)(i + 1), entry.Type, entry.Name))
                            {
                                break;
                            }
                        }

                        var totalLen = FuseConstants.OutHeaderSize + written;
                        FuseWireProtocol.WriteOutHeader(reply.AsSpan(0, FuseConstants.OutHeaderSize), totalLen, 0, header.Unique);
                        WriteReply(reply, totalLen);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(reply);
                    }
                    return;
                }

                case FuseOpcodes.ReleaseDir:
                {
                    var (fh, _) = bodyLen >= 8 ? FuseWireProtocol.ReadReleaseIn(bodyMem.Span) : (0ul, 0u);
                    var err = await _ops.ReleaseDirAsync(header.NodeId, fh, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendEmptyOkReply(header.Unique);
                    return;
                }

                case FuseOpcodes.Open:
                {
                    var (flags, _) = bodyLen >= 4 ? FuseWireProtocol.ReadOpenIn(bodyMem.Span) : (0u, 0u);
                    var (err, fh, openFlags) = await _ops.OpenAsync(header.NodeId, flags, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendOpenOutReply(header.Unique, fh, openFlags);
                    return;
                }

                case FuseOpcodes.Read:
                {
                    if (bodyLen < 24)
                    {
                        SendErrorReply(header.Unique, FuseErrno.EInval);
                        return;
                    }

                    var (fh, offset, reqSize, _) = FuseWireProtocol.ReadReadIn(bodyMem.Span);
                    var clampedSize = (int)Math.Clamp(reqSize, 0u, 1024u * 1024u);
                    var reply = ArrayPool<byte>.Shared.Rent(FuseConstants.OutHeaderSize + Math.Max(1, clampedSize));
                    try
                    {
                        var (err, readLen) = await _ops.ReadAsync(
                            header.NodeId,
                            fh,
                            (long)offset,
                            clampedSize,
                            reply,
                            FuseConstants.OutHeaderSize,
                            cancellationToken);
                        if (err != 0)
                        {
                            SendErrorReply(header.Unique, err);
                            return;
                        }

                        var totalLen = FuseConstants.OutHeaderSize + Math.Max(0, readLen);
                        FuseWireProtocol.WriteOutHeader(reply.AsSpan(0, FuseConstants.OutHeaderSize), totalLen, 0, header.Unique);
                        WriteReply(reply, totalLen);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(reply);
                    }
                    return;
                }

                case FuseOpcodes.Create:
                {
                    if (bodyLen < 17)
                    {
                        SendErrorReply(header.Unique, FuseErrno.EInval);
                        return;
                    }

                    var (flags, mode, _, name) = FuseWireProtocol.ReadCreateIn(bodyMem.Span);
                    var (err, nodeId, generation, attr, fh, openFlags) =
                        await _ops.CreateAsync(header.NodeId, name, mode, flags, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    var reply = ArrayPool<byte>.Shared.Rent(FuseConstants.OutHeaderSize + FuseConstants.CreateOutSize);
                    try
                    {
                        var totalLen = FuseConstants.OutHeaderSize + FuseConstants.CreateOutSize;
                        FuseWireProtocol.WriteOutHeader(reply.AsSpan(0, FuseConstants.OutHeaderSize), totalLen, 0, header.Unique);
                        FuseWireProtocol.WriteEntryOut(
                            reply.AsSpan(FuseConstants.OutHeaderSize, FuseConstants.EntryOutSize),
                            nodeId,
                            generation,
                            EntryValidSeconds,
                            AttrValidSeconds,
                            attr);
                        FuseWireProtocol.WriteOpenOut(
                            reply.AsSpan(FuseConstants.OutHeaderSize + FuseConstants.EntryOutSize, FuseConstants.OpenOutSize),
                            fh,
                            openFlags);
                        WriteReply(reply, totalLen);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(reply);
                    }
                    return;
                }

                case FuseOpcodes.Write:
                {
                    if (bodyLen < 40)
                    {
                        SendErrorReply(header.Unique, FuseErrno.EInval);
                        return;
                    }

                    var (fh, offset, writeSize, _, dataOffset) = FuseWireProtocol.ReadWriteIn(bodyMem.Span);
                    var available = Math.Min((int)writeSize, Math.Max(0, bodyLen - dataOffset));
                    var dataSlice = bodyMem.Slice(dataOffset, available);
                    var (err, bytesWritten) = await _ops.WriteAsync(header.NodeId, fh, (long)offset, dataSlice, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    var reply = ArrayPool<byte>.Shared.Rent(FuseConstants.OutHeaderSize + FuseConstants.WriteOutSize);
                    try
                    {
                        var totalLen = FuseConstants.OutHeaderSize + FuseConstants.WriteOutSize;
                        FuseWireProtocol.WriteOutHeader(reply.AsSpan(0, FuseConstants.OutHeaderSize), totalLen, 0, header.Unique);
                        FuseWireProtocol.WriteWriteOut(reply.AsSpan(FuseConstants.OutHeaderSize, FuseConstants.WriteOutSize), (uint)bytesWritten);
                        WriteReply(reply, totalLen);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(reply);
                    }
                    return;
                }

                case FuseOpcodes.Flush:
                {
                    var fh = bodyLen >= 8 ? FuseWireProtocol.ReadFlushHandle(bodyMem.Span) : 0ul;
                    var err = await _ops.FlushAsync(header.NodeId, fh, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendEmptyOkReply(header.Unique);
                    return;
                }

                case FuseOpcodes.Release:
                {
                    var (fh, flags) = bodyLen >= 12 ? FuseWireProtocol.ReadReleaseIn(bodyMem.Span) : (0ul, 0u);
                    var err = await _ops.ReleaseAsync(header.NodeId, fh, flags, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendEmptyOkReply(header.Unique);
                    return;
                }

                case FuseOpcodes.Fsync:
                case FuseOpcodes.FsyncDir:
                    SendEmptyOkReply(header.Unique);
                    return;

                case FuseOpcodes.MkDir:
                {
                    if (bodyLen < 9)
                    {
                        SendErrorReply(header.Unique, FuseErrno.EInval);
                        return;
                    }

                    var (mode, _, name) = FuseWireProtocol.ReadMkDirIn(bodyMem.Span);
                    var (err, nodeId, generation, attr) = await _ops.MkDirAsync(header.NodeId, name, mode, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendEntryOutReply(header.Unique, nodeId, generation, attr);
                    return;
                }

                case FuseOpcodes.Unlink:
                {
                    var name = FuseWireProtocol.ReadNullTerminatedUtf8(bodyMem.Span, out _);
                    var err = await _ops.UnlinkAsync(header.NodeId, name, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendEmptyOkReply(header.Unique);
                    return;
                }

                case FuseOpcodes.RmDir:
                {
                    var name = FuseWireProtocol.ReadNullTerminatedUtf8(bodyMem.Span, out _);
                    var err = await _ops.RmDirAsync(header.NodeId, name, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendEmptyOkReply(header.Unique);
                    return;
                }

                case FuseOpcodes.Rename:
                case FuseOpcodes.Rename2:
                {
                    var isRename2 = header.Opcode == FuseOpcodes.Rename2;
                    var minSize = isRename2 ? 18 : 10;
                    if (bodyLen < minSize)
                    {
                        SendErrorReply(header.Unique, FuseErrno.EInval);
                        return;
                    }

                    var (newDir, flags, oldName, newName) = FuseWireProtocol.ReadRenameIn(bodyMem.Span, isRename2);
                    var err = await _ops.RenameAsync(header.NodeId, oldName, newDir, newName, flags, cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    SendEmptyOkReply(header.Unique);
                    return;
                }

                case FuseOpcodes.StatFs:
                {
                    var (err, blocks, bfree, bavail, bsize) = await _ops.StatFsAsync(cancellationToken);
                    if (err != 0)
                    {
                        SendErrorReply(header.Unique, err);
                        return;
                    }

                    var reply = ArrayPool<byte>.Shared.Rent(FuseConstants.OutHeaderSize + FuseConstants.StatFsOutSize);
                    try
                    {
                        var totalLen = FuseConstants.OutHeaderSize + FuseConstants.StatFsOutSize;
                        FuseWireProtocol.WriteOutHeader(reply.AsSpan(0, FuseConstants.OutHeaderSize), totalLen, 0, header.Unique);
                        FuseWireProtocol.WriteStatFsOut(
                            reply.AsSpan(FuseConstants.OutHeaderSize, FuseConstants.StatFsOutSize),
                            blocks,
                            bfree,
                            bavail,
                            bsize);
                        WriteReply(reply, totalLen);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(reply);
                    }
                    return;
                }

                case FuseOpcodes.GetXattr:
                case FuseOpcodes.ListXattr:
                case FuseOpcodes.SetXattr:
                case FuseOpcodes.RemoveXattr:
                case FuseOpcodes.ReadDirPlus:
                case FuseOpcodes.Lseek:
                case FuseOpcodes.Access:
                case FuseOpcodes.ReadLink:
                case FuseOpcodes.SymLink:
                case FuseOpcodes.Link:
                case FuseOpcodes.MkNod:
                    SendErrorReply(header.Unique, FuseErrno.ENoSys);
                    return;

                default:
                    SendErrorReply(header.Unique, FuseErrno.ENoSys);
                    return;
            }
        }
        catch (OperationCanceledException)
        {
            if (FuseWireProtocol.TryReadInHeader(reqBuffer.AsSpan(0, packetLen), out var header))
            {
                SendErrorReply(header.Unique, FuseErrno.EIo);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unhandled exception while processing FUSE packet.");
            if (FuseWireProtocol.TryReadInHeader(reqBuffer.AsSpan(0, packetLen), out var header))
            {
                SendErrorReply(header.Unique, FuseErrno.EIo);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reqBuffer);
        }
    }

    private void SendEntryOutReply(ulong unique, ulong nodeId, ulong generation, in FuseAttr attr)
    {
        var reply = ArrayPool<byte>.Shared.Rent(FuseConstants.OutHeaderSize + FuseConstants.EntryOutSize);
        try
        {
            var totalLen = FuseConstants.OutHeaderSize + FuseConstants.EntryOutSize;
            FuseWireProtocol.WriteOutHeader(reply.AsSpan(0, FuseConstants.OutHeaderSize), totalLen, 0, unique);
            FuseWireProtocol.WriteEntryOut(
                reply.AsSpan(FuseConstants.OutHeaderSize, FuseConstants.EntryOutSize),
                nodeId,
                generation,
                EntryValidSeconds,
                AttrValidSeconds,
                attr);
            WriteReply(reply, totalLen);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reply);
        }
    }

    private void SendAttrOutReply(ulong unique, in FuseAttr attr)
    {
        var reply = ArrayPool<byte>.Shared.Rent(FuseConstants.OutHeaderSize + FuseConstants.AttrOutSize);
        try
        {
            var totalLen = FuseConstants.OutHeaderSize + FuseConstants.AttrOutSize;
            FuseWireProtocol.WriteOutHeader(reply.AsSpan(0, FuseConstants.OutHeaderSize), totalLen, 0, unique);
            FuseWireProtocol.WriteAttrOut(
                reply.AsSpan(FuseConstants.OutHeaderSize, FuseConstants.AttrOutSize),
                AttrValidSeconds,
                attr);
            WriteReply(reply, totalLen);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reply);
        }
    }

    private void SendOpenOutReply(ulong unique, ulong fh, uint openFlags)
    {
        var reply = ArrayPool<byte>.Shared.Rent(FuseConstants.OutHeaderSize + FuseConstants.OpenOutSize);
        try
        {
            var totalLen = FuseConstants.OutHeaderSize + FuseConstants.OpenOutSize;
            FuseWireProtocol.WriteOutHeader(reply.AsSpan(0, FuseConstants.OutHeaderSize), totalLen, 0, unique);
            FuseWireProtocol.WriteOpenOut(
                reply.AsSpan(FuseConstants.OutHeaderSize, FuseConstants.OpenOutSize),
                fh,
                openFlags);
            WriteReply(reply, totalLen);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reply);
        }
    }

    private void SendEmptyOkReply(ulong unique)
    {
        var reply = ArrayPool<byte>.Shared.Rent(FuseConstants.OutHeaderSize);
        try
        {
            var len = FuseWireProtocol.WriteEmptyOkReply(reply, unique);
            WriteReply(reply, len);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reply);
        }
    }

    private void SendErrorReply(ulong unique, int errnoPositive)
    {
        var reply = ArrayPool<byte>.Shared.Rent(FuseConstants.OutHeaderSize);
        try
        {
            var len = FuseWireProtocol.WriteErrorReply(reply, unique, errnoPositive);
            WriteReply(reply, len);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reply);
        }
    }

    private void WriteReply(byte[] buffer, int length)
    {
        var fd = Volatile.Read(ref _fuseFd);
        if (fd < 0)
        {
            return;
        }

        lock (_writeLock)
        {
            fd = Volatile.Read(ref _fuseFd);
            if (fd < 0)
            {
                return;
            }

            long written;
            do
            {
                written = libc_write(fd, buffer, (nuint)length);
            }
            while (written < 0 && Marshal.GetLastPInvokeError() == EIntr);

            if (written < 0)
            {
                var err = Marshal.GetLastPInvokeError();
                if (err != ENoEnt && err != ENoDev && err != EBadf)
                {
                    _logger.LogDebug("FUSE write failed (errno={Errno}, len={Len}).", err, length);
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();

        if (!string.IsNullOrWhiteSpace(_mountPoint) && FuseMountHelper.IsMountedAt(_mountPoint))
        {
            FuseMountHelper.TryUnmount(_mountPoint, lazyFallback: true);
        }

        try
        {
            _readThread?.Join(1500);
        }
        catch
        {
        }

        var fd = Interlocked.Exchange(ref _fuseFd, -1);
        if (fd >= 0)
        {
            libc_close(fd);
        }

        _initialized.Dispose();
        _cts.Dispose();
    }

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern long libc_read(int fd, byte[] buf, nuint count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern long libc_write(int fd, byte[] buf, nuint count);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int libc_close(int fd);
}

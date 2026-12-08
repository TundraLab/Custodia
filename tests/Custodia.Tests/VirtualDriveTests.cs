using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Integration;
using TundraDrive.Core.Models;
using TundraDrive.Core.Persistence;
using TundraDrive.Core.Sync;
using TundraDrive.Core.VirtualDrive;
using TundraDrive.Desktop.Localization;
using TundraDrive.Desktop.Services;

namespace TundraDrive.Tests;

public sealed class VirtualDriveTests
{
    [Fact]
    public void FuseWireProtocol_StructSizesAndSerialization_MatchLinuxKernelAbi()
    {
        Assert.Equal(40, FuseConstants.InHeaderSize);
        Assert.Equal(16, FuseConstants.OutHeaderSize);
        Assert.Equal(64, FuseConstants.InitOutSize);
        Assert.Equal(24, FuseConstants.CompatInitOutSize);
        Assert.Equal(88, FuseConstants.AttrSize);
        Assert.Equal(128, FuseConstants.EntryOutSize);
        Assert.Equal(104, FuseConstants.AttrOutSize);
        Assert.Equal(16, FuseConstants.OpenOutSize);
        Assert.Equal(8, FuseConstants.WriteOutSize);
        Assert.Equal(80, FuseConstants.StatFsOutSize);
        Assert.Equal(24, FuseConstants.DirentHeaderSize);
        Assert.Equal(144, FuseConstants.CreateOutSize);

        var shortBuf = new byte[39];
        Assert.False(FuseWireProtocol.TryReadInHeader(shortBuf, out _));

        var inHeaderBuf = new byte[FuseConstants.InHeaderSize];
        var inHeaderSpan = inHeaderBuf.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(inHeaderSpan[0..4], 52u);
        BinaryPrimitives.WriteUInt32LittleEndian(inHeaderSpan[4..8], FuseOpcodes.Lookup);
        BinaryPrimitives.WriteUInt64LittleEndian(inHeaderSpan[8..16], 999UL);
        BinaryPrimitives.WriteUInt64LittleEndian(inHeaderSpan[16..24], 2UL);
        BinaryPrimitives.WriteUInt32LittleEndian(inHeaderSpan[24..28], 1000u);
        BinaryPrimitives.WriteUInt32LittleEndian(inHeaderSpan[28..32], 1000u);
        BinaryPrimitives.WriteUInt32LittleEndian(inHeaderSpan[32..36], 4321u);

        Assert.True(FuseWireProtocol.TryReadInHeader(inHeaderBuf, out var parsed));
        Assert.Equal(52u, parsed.Len);
        Assert.Equal(FuseOpcodes.Lookup, parsed.Opcode);
        Assert.Equal(999UL, parsed.Unique);
        Assert.Equal(2UL, parsed.NodeId);
        Assert.Equal(1000u, parsed.Uid);
        Assert.Equal(1000u, parsed.Gid);
        Assert.Equal(4321u, parsed.Pid);

        var errReply = new byte[FuseConstants.OutHeaderSize];
        var errLen = FuseWireProtocol.WriteErrorReply(errReply, 77UL, FuseErrno.ENoEnt);
        Assert.Equal(FuseConstants.OutHeaderSize, errLen);
        Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(errReply[0..4]));
        Assert.Equal(-FuseErrno.ENoEnt, BinaryPrimitives.ReadInt32LittleEndian(errReply[4..8]));
        Assert.Equal(77UL, BinaryPrimitives.ReadUInt64LittleEndian(errReply[8..16]));

        var initModern = new byte[FuseConstants.InitOutSize];
        var modernSize = FuseWireProtocol.WriteInitOut(initModern, 7, 38, 256 * 1024, 128 * 1024);
        Assert.Equal(FuseConstants.InitOutSize, modernSize);
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(initModern[0..4]));
        Assert.Equal(23u, BinaryPrimitives.ReadUInt32LittleEndian(initModern[4..8]));
        Assert.Equal(128u * 1024u, BinaryPrimitives.ReadUInt32LittleEndian(initModern[8..12]));

        var initLegacy = new byte[FuseConstants.InitOutSize];
        var legacySize = FuseWireProtocol.WriteInitOut(initLegacy, 7, 22, 64 * 1024, 64 * 1024);
        Assert.Equal(FuseConstants.CompatInitOutSize, legacySize);
        Assert.Equal(22u, BinaryPrimitives.ReadUInt32LittleEndian(initLegacy[4..8]));

        var dirBuf = new byte[64];
        var offset = 0;
        Assert.True(FuseWireProtocol.TryAppendDirent(dirBuf, ref offset, 1UL, 1UL, FuseConstants.DtDir, "a"));
        Assert.Equal(32, offset);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(dirBuf[16..20]));
        Assert.True(FuseWireProtocol.TryAppendDirent(dirBuf, ref offset, 2UL, 2UL, FuseConstants.DtReg, "12345678"));
        Assert.Equal(64, offset);
        Assert.False(FuseWireProtocol.TryAppendDirent(dirBuf, ref offset, 3UL, 3UL, FuseConstants.DtReg, "x"));
        Assert.Equal(64, offset);
    }

    [Fact]
    public async Task VirtualFs_RootAndLanguageSwitch_ExposesLocalizedFoldersAndDotDirectory()
    {
        var tempRoot = CreateTempDir("custodia-vfs-lang");
        try
        {
            var client = new InMemoryVfsDriveClient();
            var sync = new InMemoryVfsSyncService();
            using var vfs = CreateVfs(client, sync, tempRoot, isEnglish: false);

            var (rdErr, ptEntries) = await vfs.ReadDirAsync(GoogleDriveVirtualFileSystem.RootIno, 0, CancellationToken.None);
            Assert.Equal(0, rdErr);
            Assert.Contains(ptEntries, e => e.Name == "Meu Drive" && e.Type == FuseConstants.DtDir);
            Assert.Contains(ptEntries, e => e.Name == "Compartilhados comigo" && e.Type == FuseConstants.DtDir);
            Assert.Contains(ptEntries, e => e.Name == ".directory" && e.Type == FuseConstants.DtReg);
            Assert.Contains(ptEntries, e => e.Name == ".trackerignore" && e.Type == FuseConstants.DtReg);
            Assert.Contains(ptEntries, e => e.Name == ".nomedia" && e.Type == FuseConstants.DtReg);

            var (lkErr, dotIno, _, _) = await vfs.LookupAsync(GoogleDriveVirtualFileSystem.RootIno, ".directory", CancellationToken.None);
            Assert.Equal(0, lkErr);
            var (opErr, dotFh, _) = await vfs.OpenAsync(dotIno, FuseConstants.ORdOnly, CancellationToken.None);
            Assert.Equal(0, opErr);
            var buf = new byte[256];
            var (readErr, readCount) = await vfs.ReadAsync(dotIno, dotFh, 0, buf.Length, buf, 0, CancellationToken.None);
            Assert.Equal(0, readErr);
            var dotText = Encoding.UTF8.GetString(buf, 0, readCount);
            Assert.Contains("Icon=custodia", dotText, StringComparison.Ordinal);
            await vfs.ReleaseAsync(dotIno, dotFh, 0, CancellationToken.None);

            var (tiErr, tiIno, _, _) = await vfs.LookupAsync(GoogleDriveVirtualFileSystem.RootIno, ".trackerignore", CancellationToken.None);
            Assert.Equal(0, tiErr);
            var (tiOpenErr, tiFh, _) = await vfs.OpenAsync(tiIno, FuseConstants.ORdOnly, CancellationToken.None);
            Assert.Equal(0, tiOpenErr);
            var (tiReadErr, tiReadCount) = await vfs.ReadAsync(tiIno, tiFh, 0, buf.Length, buf, 0, CancellationToken.None);
            Assert.Equal(0, tiReadErr);
            Assert.Equal(0, tiReadCount);
            await vfs.ReleaseAsync(tiIno, tiFh, 0, CancellationToken.None);

            vfs.SetLanguage(true);
            var (rdEnErr, enEntries) = await vfs.ReadDirAsync(GoogleDriveVirtualFileSystem.RootIno, 0, CancellationToken.None);
            Assert.Equal(0, rdEnErr);
            Assert.Contains(enEntries, e => e.Name == "My Drive" && e.Type == FuseConstants.DtDir);
            Assert.Contains(enEntries, e => e.Name == "Shared with me" && e.Type == FuseConstants.DtDir);
            Assert.Contains(enEntries, e => e.Name == ".trackerignore" && e.Type == FuseConstants.DtReg);
            Assert.Contains(enEntries, e => e.Name == ".nomedia" && e.Type == FuseConstants.DtReg);
            Assert.DoesNotContain(enEntries, e => e.Name == "Meu Drive");
        }
        finally
        {
            CleanupTempDir(tempRoot);
        }
    }

    [Fact]
    public async Task VirtualFs_LazyDownloadAndCacheHit_DownloadsOnlyOnFirstRead()
    {
        var tempRoot = CreateTempDir("custodia-vfs-lazy");
        try
        {
            var client = new InMemoryVfsDriveClient();
            client.AddRemoteFile("root", "f-notes", "notes.txt", "text/plain", Encoding.UTF8.GetBytes("hello custodia"));
            var sync = new InMemoryVfsSyncService();
            using var vfs = CreateVfs(client, sync, tempRoot, isEnglish: false);

            var (lkErr, nodeIno, _, attr) = await vfs.LookupAsync(GoogleDriveVirtualFileSystem.MyDriveIno, "notes.txt", CancellationToken.None);
            Assert.Equal(0, lkErr);
            Assert.Equal(14UL, attr.Size);
            Assert.Equal(0, client.DownloadCalls);

            var (openErr, fh, _) = await vfs.OpenAsync(nodeIno, FuseConstants.ORdOnly, CancellationToken.None);
            Assert.Equal(0, openErr);
            Assert.Equal(0, client.DownloadCalls);

            var buf = new byte[64];
            var (readErr1, readLen1) = await vfs.ReadAsync(nodeIno, fh, 0, buf.Length, buf, 0, CancellationToken.None);
            Assert.Equal(0, readErr1);
            Assert.Equal("hello custodia", Encoding.UTF8.GetString(buf, 0, readLen1));
            Assert.Equal(1, client.DownloadCalls);

            await vfs.ReleaseAsync(nodeIno, fh, 0, CancellationToken.None);

            var (openErr2, fh2, _) = await vfs.OpenAsync(nodeIno, FuseConstants.ORdOnly, CancellationToken.None);
            Assert.Equal(0, openErr2);
            Array.Clear(buf);
            var (readErr2, readLen2) = await vfs.ReadAsync(nodeIno, fh2, 0, buf.Length, buf, 0, CancellationToken.None);
            Assert.Equal(0, readErr2);
            Assert.Equal("hello custodia", Encoding.UTF8.GetString(buf, 0, readLen2));
            Assert.Equal(1, client.DownloadCalls);
            await vfs.ReleaseAsync(nodeIno, fh2, 0, CancellationToken.None);
        }
        finally
        {
            CleanupTempDir(tempRoot);
        }
    }

    [Fact]
    public async Task VirtualFs_GoogleWorkspaceDocs_ExportsPdfWithDirectIoAndCreatesDesktopLinks()
    {
        var tempRoot = CreateTempDir("custodia-vfs-ws");
        try
        {
            var client = new InMemoryVfsDriveClient();
            client.AddRemoteFile(
                "root",
                "gdoc-1",
                "Spec",
                "application/vnd.google-apps.document",
                [],
                isWorkspaceDoc: true,
                exportBytes: Encoding.ASCII.GetBytes("%PDF-1.4\nSpecContent\n"),
                webViewLink: "https://docs.google.com/document/d/gdoc-1/edit");
            client.AddRemoteFile(
                "root",
                "gform-1",
                "Survey",
                "application/vnd.google-apps.form",
                [],
                isWorkspaceDoc: true,
                webViewLink: "https://docs.google.com/forms/d/form-1/edit");

            var sync = new InMemoryVfsSyncService();
            using var vfs = CreateVfs(client, sync, tempRoot, isEnglish: false);

            var (dirErr, entries) = await vfs.ReadDirAsync(GoogleDriveVirtualFileSystem.MyDriveIno, 0, CancellationToken.None);
            Assert.Equal(0, dirErr);
            Assert.Contains(entries, e => e.Name == "Spec.pdf" && e.Type == FuseConstants.DtReg);
            Assert.Contains(entries, e => e.Name == "Survey.desktop" && e.Type == FuseConstants.DtReg);

            var (lkDocErr, docIno, _, _) = await vfs.LookupAsync(GoogleDriveVirtualFileSystem.MyDriveIno, "Spec.pdf", CancellationToken.None);
            Assert.Equal(0, lkDocErr);
            var (openDocErr, docFh, docOpenFlags) = await vfs.OpenAsync(docIno, FuseConstants.ORdOnly, CancellationToken.None);
            Assert.Equal(0, openDocErr);
            Assert.NotEqual(0u, docOpenFlags & FuseConstants.FOpenDirectIo);

            var pdfBuf = new byte[128];
            var (readDocErr, readDocLen) = await vfs.ReadAsync(docIno, docFh, 0, pdfBuf.Length, pdfBuf, 0, CancellationToken.None);
            Assert.Equal(0, readDocErr);
            Assert.Equal("%PDF-1.4\nSpecContent\n", Encoding.ASCII.GetString(pdfBuf, 0, readDocLen));
            Assert.Equal(("gdoc-1", "application/pdf"), Assert.Single(client.ExportCalls));
            await vfs.ReleaseAsync(docIno, docFh, 0, CancellationToken.None);

            var (lkFormErr, formIno, _, _) = await vfs.LookupAsync(GoogleDriveVirtualFileSystem.MyDriveIno, "Survey.desktop", CancellationToken.None);
            Assert.Equal(0, lkFormErr);
            var (openFormErr, formFh, _) = await vfs.OpenAsync(formIno, FuseConstants.ORdOnly, CancellationToken.None);
            Assert.Equal(0, openFormErr);

            var linkBuf = new byte[512];
            var (readFormErr, readFormLen) = await vfs.ReadAsync(formIno, formFh, 0, linkBuf.Length, linkBuf, 0, CancellationToken.None);
            Assert.Equal(0, readFormErr);
            var desktopText = Encoding.UTF8.GetString(linkBuf, 0, readFormLen);
            Assert.Contains("Type=Link", desktopText, StringComparison.Ordinal);
            Assert.Contains("URL=https://docs.google.com/forms/d/form-1/edit", desktopText, StringComparison.Ordinal);
            await vfs.ReleaseAsync(formIno, formFh, 0, CancellationToken.None);
        }
        finally
        {
            CleanupTempDir(tempRoot);
        }
    }

    [Fact]
    public async Task VirtualFs_CreateWriteFlushAtomicRenameAndMutations_BehaveCorrectly()
    {
        var tempRoot = CreateTempDir("custodia-vfs-rw");
        try
        {
            var client = new InMemoryVfsDriveClient();
            var sync = new InMemoryVfsSyncService
            {
                Account = new DriveAccount
                {
                    Id = "acc-1",
                    IsConnected = true,
                    EmailAddress = "user@test.com",
                    Quota = new StorageQuotaInfo
                    {
                        LimitBytes = 100L * 4096,
                        UsageBytes = 25L * 4096
                    }
                }
            };
            using var vfs = CreateVfs(client, sync, tempRoot, isEnglish: false);

            // 1. Standard create -> write -> flush -> release uploads once with exact filename
            var (createErr, fileIno, _, _, fileFh, _) = await vfs.CreateAsync(
                GoogleDriveVirtualFileSystem.MyDriveIno,
                "report.txt",
                0b110_100_100,
                FuseConstants.OWrOnly,
                CancellationToken.None);
            Assert.Equal(0, createErr);

            var v1Bytes = Encoding.UTF8.GetBytes("v1");
            var (writeErr, written) = await vfs.WriteAsync(fileIno, fileFh, 0, v1Bytes, CancellationToken.None);
            Assert.Equal(0, writeErr);
            Assert.Equal(v1Bytes.Length, written);

            Assert.Equal(0, await vfs.FlushAsync(fileIno, fileFh, CancellationToken.None));
            Assert.Equal(0, await vfs.ReleaseAsync(fileIno, fileFh, 0, CancellationToken.None));

            var firstUpload = Assert.Single(client.UploadCalls);
            Assert.Equal("report.txt", firstUpload.FileName);
            Assert.Null(firstUpload.ExistingRemoteId);
            var reportRemoteId = firstUpload.ResultRemoteId;

            var (openReadErr, readFh, _) = await vfs.OpenAsync(fileIno, FuseConstants.ORdOnly, CancellationToken.None);
            Assert.Equal(0, openReadErr);
            var readBuf = new byte[64];
            var (readErr, readLen) = await vfs.ReadAsync(fileIno, readFh, 0, readBuf.Length, readBuf, 0, CancellationToken.None);
            Assert.Equal(0, readErr);
            Assert.Equal("v1", Encoding.UTF8.GetString(readBuf, 0, readLen));
            Assert.Equal(0, client.DownloadCalls);
            await vfs.ReleaseAsync(fileIno, readFh, 0, CancellationToken.None);

            // 2. Atomic save (.goutputstream-XYZ) defers upload until rename onto report.txt
            var (tmpCreateErr, tmpIno, _, _, tmpFh, _) = await vfs.CreateAsync(
                GoogleDriveVirtualFileSystem.MyDriveIno,
                ".goutputstream-XYZ",
                0b110_100_100,
                FuseConstants.OWrOnly,
                CancellationToken.None);
            Assert.Equal(0, tmpCreateErr);

            var v2Bytes = Encoding.UTF8.GetBytes("v2-atomic");
            var (tmpWriteErr, _) = await vfs.WriteAsync(tmpIno, tmpFh, 0, v2Bytes, CancellationToken.None);
            Assert.Equal(0, tmpWriteErr);
            Assert.Equal(0, await vfs.FlushAsync(tmpIno, tmpFh, CancellationToken.None));
            Assert.Equal(0, await vfs.ReleaseAsync(tmpIno, tmpFh, 0, CancellationToken.None));
            Assert.Single(client.UploadCalls);

            var atomicRenameErr = await vfs.RenameAsync(
                GoogleDriveVirtualFileSystem.MyDriveIno,
                ".goutputstream-XYZ",
                GoogleDriveVirtualFileSystem.MyDriveIno,
                "report.txt",
                0,
                CancellationToken.None);
            Assert.Equal(0, atomicRenameErr);
            Assert.Equal(2, client.UploadCalls.Count);
            var secondUpload = client.UploadCalls[1];
            Assert.Equal("report.txt", secondUpload.FileName);
            Assert.Equal(reportRemoteId, secondUpload.ExistingRemoteId);

            // 3. MkDir, standard Rename, Unlink, RmDir, StatFs
            var (mkdirErr, subDirIno, _, _) = await vfs.MkDirAsync(
                GoogleDriveVirtualFileSystem.MyDriveIno,
                "Work",
                0b111_101_101,
                CancellationToken.None);
            Assert.Equal(0, mkdirErr);
            var createdFolder = Assert.Single(client.CreateFolderCalls);
            Assert.Equal(("Work", "root"), (createdFolder.Name, createdFolder.ParentId));

            var moveErr = await vfs.RenameAsync(
                GoogleDriveVirtualFileSystem.MyDriveIno,
                "report.txt",
                subDirIno,
                "report-final.txt",
                0,
                CancellationToken.None);
            Assert.Equal(0, moveErr);
            Assert.Single(client.MoveCalls);
            Assert.Equal((reportRemoteId, createdFolder.ResultRemoteId, "report-final.txt"), (client.MoveCalls[0].RemoteId, client.MoveCalls[0].DestinationParentId, client.MoveCalls[0].NewName));

            Assert.Equal(0, await vfs.UnlinkAsync(subDirIno, "report-final.txt", CancellationToken.None));
            Assert.Contains(reportRemoteId, client.TrashCalls);

            Assert.Equal(0, await vfs.RmDirAsync(GoogleDriveVirtualFileSystem.MyDriveIno, "Work", CancellationToken.None));
            Assert.Equal(2, client.TrashCalls.Count);

            var (statErr, totalBlocks, freeBlocks, availBlocks, blockSize) = await vfs.StatFsAsync(CancellationToken.None);
            Assert.Equal(0, statErr);
            Assert.Equal(4096u, blockSize);
            Assert.Equal(100UL, totalBlocks);
            Assert.Equal(75UL, freeBlocks);
            Assert.Equal(75UL, availBlocks);
        }
        finally
        {
            CleanupTempDir(tempRoot);
        }
    }

    [Fact]
    public async Task VirtualFs_StatusResolverAndActionHandler_IntegrateCleanly()
    {
        var tempRoot = CreateTempDir("custodia-vfs-int");
        var mountDir = Path.Combine(tempRoot, "Custódia");
        Directory.CreateDirectory(mountDir);

        try
        {
            var client = new InMemoryVfsDriveClient();
            client.AddRemoteFile(
                "root",
                "rem-notes",
                "notes.txt",
                "text/plain",
                Encoding.UTF8.GetBytes("abc"),
                webViewLink: "https://drive.google.com/file/d/rem-notes/view");
            client.AddRemoteFolder("shared", "shared-dir-1", "SharedProject");

            var sync = new InMemoryVfsSyncService();
            using var vfs = CreateVfs(client, sync, tempRoot, isEnglish: false);
            await vfs.LookupAsync(GoogleDriveVirtualFileSystem.MyDriveIno, "notes.txt", CancellationToken.None);
            await vfs.LookupAsync(GoogleDriveVirtualFileSystem.SharedIno, "SharedProject", CancellationToken.None);

            var vfsService = new FakeVirtualDriveService(mountDir, vfs);
            var settings = new InMemorySettingsService();
            using var resolver = new FileManagerStatusResolver(sync, new EmptyRepository(), settings, vfsService);

            var rootStatus = await resolver.ResolveStatusAsync(mountDir);
            Assert.Equal("synced", rootStatus.State);
            Assert.Equal(FileManagerEmblems.EmblemSynced, rootStatus.Emblem);
            Assert.True(rootStatus.IsSyncRoot);
            Assert.False(rootStatus.CanCopyLink);
            Assert.False(rootStatus.CanAddFolder);

            var notePath = Path.Combine(mountDir, "Meu Drive", "notes.txt");
            var noteStatus = await resolver.ResolveStatusAsync(notePath);
            Assert.Equal("synced", noteStatus.State);
            Assert.Equal(FileManagerEmblems.EmblemSynced, noteStatus.Emblem);
            Assert.Equal("rem-notes", noteStatus.RemoteId);
            Assert.True(noteStatus.CanCopyLink);
            Assert.Equal("https://drive.google.com/file/d/rem-notes/view", noteStatus.DriveUrl);

            var sharedDirPath = Path.Combine(mountDir, "Compartilhados comigo");
            var sharedRootStatus = await resolver.ResolveStatusAsync(sharedDirPath);
            Assert.Equal("shared-with-me", sharedRootStatus.RemoteId);
            Assert.False(sharedRootStatus.CanCopyLink);

            var loc = new LocalizationService();
            var notify = new RecordingNotificationService();
            var handler = new FileManagerActionHandler(
                sync,
                client,
                resolver,
                notify,
                loc,
                NullLogger<FileManagerActionHandler>.Instance,
                vfsService);

            string? copiedLink = null;
            handler.CopyTextCallback = text =>
            {
                copiedLink = text;
                return Task.CompletedTask;
            };

            var syncResult = await handler.ExecuteAsync(new FileManagerActionRequest("sync", [notePath]));
            Assert.True(syncResult.Ok);
            Assert.Contains(notePath, vfsService.InvalidatedPaths);

            var addFolderResult = await handler.ExecuteAsync(new FileManagerActionRequest("add_folder", [Path.Combine(mountDir, "Meu Drive")]));
            Assert.False(addFolderResult.Ok);
            Assert.Equal("no_eligible_folders", addFolderResult.Error);

            var copyRootResult = await handler.ExecuteAsync(new FileManagerActionRequest("copy_link", [mountDir]));
            Assert.True(copyRootResult.Ok);
            Assert.Empty(sync.EnabledLinkIds);
            Assert.Equal("https://drive.google.com/drive/my-drive", copiedLink);

            var copySharedResult = await handler.ExecuteAsync(new FileManagerActionRequest("copy_link", [sharedDirPath]));
            Assert.True(copySharedResult.Ok);
            Assert.Empty(sync.EnabledLinkIds);
            Assert.Equal("https://drive.google.com/drive/shared-with-me", copiedLink);

            var copyNoteResult = await handler.ExecuteAsync(new FileManagerActionRequest("copy_link", [notePath]));
            Assert.True(copyNoteResult.Ok);
            Assert.Contains("rem-notes", sync.EnabledLinkIds);
            Assert.Equal("https://drive.google.com/file/d/rem-notes/view?usp=sharing", copiedLink);
        }
        finally
        {
            CleanupTempDir(tempRoot);
        }
    }

    [Fact]
    public async Task FuseSession_LiveKernelMountSmokeTest_PerformsRealPosixFileOperations()
    {
        if (!FuseMountHelper.IsFuseAvailable())
        {
            return;
        }

        var tempRoot = CreateTempDir("custodia-vfs-live");
        var mountDir = Path.Combine(tempRoot, "CustodiaMount");
        var cacheDir = Path.Combine(tempRoot, "cache");
        var stagingDir = Path.Combine(tempRoot, "staging");
        Directory.CreateDirectory(mountDir);
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(stagingDir);

        var client = new InMemoryVfsDriveClient();
        client.AddRemoteFile("root", "live-hello", "hello.txt", "text/plain", Encoding.UTF8.GetBytes("hello from drive"));
        var sync = new InMemoryVfsSyncService();

        using var vfs = new GoogleDriveVirtualFileSystem(
            client,
            sync,
            cacheDir,
            stagingDir,
            isEnglish: false,
            NullLogger.Instance);

        FuseSession? session = null;
        try
        {
            var fuseFd = FuseMountHelper.MountAndReceiveFuseFd(mountDir, out var mountErr);
            Assert.True(fuseFd >= 0, $"MountAndReceiveFuseFd failed: {mountErr}");

            session = new FuseSession(fuseFd, mountDir, vfs, NullLogger.Instance);
            session.Start();
            Assert.True(session.WaitForInit(TimeSpan.FromSeconds(5)), "FUSE kernel handshake timed out.");
            Assert.True(FuseMountHelper.IsMountedAt(mountDir));

            var rootDirs = Directory.GetDirectories(mountDir).Select(Path.GetFileName).ToArray();
            Assert.Contains("Meu Drive", rootDirs);
            Assert.Contains("Compartilhados comigo", rootDirs);

            var dotDirectoryText = await File.ReadAllTextAsync(Path.Combine(mountDir, ".directory"));
            Assert.Contains("Icon=custodia", dotDirectoryText, StringComparison.Ordinal);

            var helloPath = Path.Combine(mountDir, "Meu Drive", "hello.txt");
            var helloText = await File.ReadAllTextAsync(helloPath);
            Assert.Equal("hello from drive", helloText);

            var createdPath = Path.Combine(mountDir, "Meu Drive", "created.txt");
            await File.WriteAllTextAsync(createdPath, "from-kernel");
            var readBack = await File.ReadAllTextAsync(createdPath);
            Assert.Equal("from-kernel", readBack);
            Assert.Contains(client.UploadCalls, u => u.FileName == "created.txt");

            var subDirPath = Path.Combine(mountDir, "Meu Drive", "SubFolder");
            Directory.CreateDirectory(subDirPath);
            Assert.True(Directory.Exists(subDirPath));
            Assert.Contains(client.CreateFolderCalls, c => c.Name == "SubFolder");

            var renamedPath = Path.Combine(mountDir, "Meu Drive", "renamed.txt");
            File.Move(createdPath, renamedPath);
            Assert.False(File.Exists(createdPath));
            Assert.True(File.Exists(renamedPath));
            Assert.Equal("from-kernel", await File.ReadAllTextAsync(renamedPath));

            File.Delete(renamedPath);
            Assert.False(File.Exists(renamedPath));

            session.Dispose();
            session = null;

            for (var i = 0; i < 20 && FuseMountHelper.IsMountedAt(mountDir); i++)
            {
                await Task.Delay(50);
            }
            Assert.False(FuseMountHelper.IsMountedAt(mountDir));
        }
        finally
        {
            if (session is not null)
            {
                try
                {
                    session.Dispose();
                }
                catch
                {
                }
            }

            if (FuseMountHelper.IsMountedAt(mountDir))
            {
                FuseMountHelper.TryUnmount(mountDir, lazyFallback: true);
            }

            CleanupTempDir(tempRoot);
        }
    }

    private static GoogleDriveVirtualFileSystem CreateVfs(
        IGoogleDriveClient client,
        IDriveSyncService sync,
        string tempRoot,
        bool isEnglish) =>
        new(
            client,
            sync,
            Path.Combine(tempRoot, "cache"),
            Path.Combine(tempRoot, "staging"),
            isEnglish,
            NullLogger.Instance);

    private static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupTempDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class FakeVirtualDriveService : IVirtualDriveService
    {
        private readonly GoogleDriveVirtualFileSystem _vfs;

        public FakeVirtualDriveService(string mountPath, GoogleDriveVirtualFileSystem vfs)
        {
            MountPath = mountPath;
            _vfs = vfs;
        }

        public bool IsMounted => true;
        public bool IsFuseAvailable => true;
        public VirtualDriveMountState State => VirtualDriveMountState.Mounted;
        public string MountPath { get; }
        public string? LastError => null;
        public List<string?> InvalidatedPaths { get; } = [];

        public event EventHandler? StateChanged { add { } remove { } }

        public Task StartOrRefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnmountAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public bool TryResolvePath(string localPath, out VirtualDriveResolvedItem? item) =>
            _vfs.TryResolvePath(MountPath, localPath, out item);

        public void InvalidatePathCache(string? localPath = null)
        {
            InvalidatedPaths.Add(localPath);
            _vfs.InvalidateCache(localPath, MountPath);
        }
    }

    private sealed class InMemorySettingsService : IAppSettingsService
    {
        public AppSettings Current { get; private set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Current = settings;
            return Task.CompletedTask;
        }

        public Task SaveSilentlyAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Current = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class EmptyRepository : ISyncStateRepository
    {
        public Task<DriveAccount?> GetAccountAsync(string accountId = "default", CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(null);
        public Task<IReadOnlyList<DriveAccount>> GetAllAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DriveAccount>>([]);
        public Task UpsertAccountAsync(DriveAccount account, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAccountAsync(string accountId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<LocalSyncFolder>> GetSyncFoldersAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LocalSyncFolder>>([]);
        public Task<IReadOnlyList<LocalSyncFolder>> GetSyncFoldersByAccountAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LocalSyncFolder>>([]);
        public Task<LocalSyncFolder?> GetSyncFolderByIdAsync(string folderId, CancellationToken cancellationToken = default) => Task.FromResult<LocalSyncFolder?>(null);
        public Task UpsertSyncFolderAsync(LocalSyncFolder folder, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> ReattachSyncFoldersByEmailAsync(string accountId, string accountEmail, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task DeleteSyncFolderAsync(string folderId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteSyncFoldersByAccountAsync(string accountId, string? accountEmail = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<TrackedFileEntry>> GetTrackedFilesByFolderAsync(string syncFolderId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TrackedFileEntry>>([]);
        public Task<TrackedFileEntry?> GetTrackedFileAsync(string syncFolderId, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult<TrackedFileEntry?>(null);
        public Task<TrackedFileEntry?> GetTrackedFileByRemoteIdAsync(string syncFolderId, string remoteFileId, CancellationToken cancellationToken = default) => Task.FromResult<TrackedFileEntry?>(null);
        public Task UpsertTrackedFileAsync(TrackedFileEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteTrackedFileAsync(string entryId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<TrackedFileEntry>> SearchTrackedFilesAsync(string query, string? syncFolderId = null, int limit = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TrackedFileEntry>>([]);
        public Task<long> AddActivityLogAsync(SyncActivityLog log, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<IReadOnlyList<SyncActivityLog>> GetActivityLogsAsync(ActivitySeverity? minSeverity = null, string? searchText = null, int limit = 250, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SyncActivityLog>>([]);
        public Task ClearActivityLogsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class InMemoryVfsSyncService : IDriveSyncService
    {
        public DriveAccount Account { get; set; } = new() { Id = "default", IsConnected = true, EmailAddress = "user@test.com" };
        public DriveAccount CurrentAccount => Account;
        public IReadOnlyList<DriveAccount> SavedAccounts => [Account];
        public bool IsSyncRunning => false;
        public bool IsOnline => true;
        public List<string> EnabledLinkIds { get; } = [];

        public event EventHandler<DriveAccount>? AccountChanged { add { } remove { } }
        public event EventHandler? AccountsListChanged { add { } remove { } }
        public event EventHandler? SyncFoldersChanged { add { } remove { } }
        public event EventHandler<TransferQueueItem>? TransferUpdated { add { } remove { } }
        public event EventHandler<SyncActivityLog>? ActivityLogged { add { } remove { } }
        public event EventHandler<bool>? ConnectivityChanged { add { } remove { } }

        public Task<bool> ProbeConnectivityAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void ReportNetworkFailure() { }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DriveAccount> ConnectAccountAsync(bool addNewAccount = false, string? customCredentialsJsonPath = null, CancellationToken cancellationToken = default) => Task.FromResult(Account);
        public Task<DriveAccount> ReconnectAccountAsync(string accountId, string? customCredentialsJsonPath = null, CancellationToken cancellationToken = default) => Task.FromResult(Account);
        public Task<DriveAccount?> SwitchAccountAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(Account);
        public Task DisconnectAccountAsync(string? accountId = null, bool deleteFolderConfiguration = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RevokeCredentialsFileAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RevokeAllAccountsAndCredentialsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DriveAccount?> RefreshAccountInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(Account);
        public Task<IReadOnlyList<LocalSyncFolder>> GetSyncFoldersAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LocalSyncFolder>>([]);
        public Task<LocalSyncFolder> AddSyncFolderAsync(string localPath, string remoteFolderId, string remoteFolderName, SyncMode mode, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateSyncModeAsync(string folderId, SyncMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateFolderCustomizationAsync(string folderId, string? customAlias, string? customColorHex, string? customIconKey, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetFolderPausedAsync(string folderId, bool isPaused, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveSyncFolderAsync(string folderId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TriggerSyncAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TriggerFolderSyncAsync(string folderId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<RemoteDriveNode> UploadSingleFileAsync(string localFilePath, string remoteFolderId = "root", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<string> DownloadRemoteFileAsync(string remoteFileId, string fileName, long sizeBytes = 0, bool isGoogleWorkspaceDoc = false, string? mimeType = null, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
        public Task TrashRemoteItemAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RestoreRemoteItemAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteRemoteItemPermanentlyAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EmptyRemoteTrashAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> EnableAnyoneLinkAsync(string remoteFileId, string itemName, bool canEdit, CancellationToken cancellationToken = default)
        {
            EnabledLinkIds.Add(remoteFileId);
            return Task.FromResult($"https://drive.google.com/file/d/{remoteFileId}/view?usp=sharing");
        }

        public IReadOnlyList<TransferQueueItem> GetTransferQueueSnapshot() => [];
        public TransferQueueStats GetTransferQueueStats() => new(0, 0, 0, 0, 0);
        public void CancelTransfer(string transferId) { }
        public void ClearCompletedTransfers() { }
    }

    private sealed class InMemoryVfsDriveClient : IGoogleDriveClient
    {
        public sealed record UploadRecord(string FileName, string ParentId, string? ExistingRemoteId, string ResultRemoteId);
        public sealed record FolderRecord(string Name, string ParentId, string ResultRemoteId);
        public sealed record MoveRecord(string RemoteId, string? DestinationParentId, string? NewName);

        private readonly object _lock = new();
        private readonly Dictionary<string, RemoteDriveNode> _nodesById = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _contentById = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _exportById = new(StringComparer.Ordinal);
        private readonly List<string> _sharedIds = [];
        private int _downloadCalls;
        private int _nextId = 1;

        public bool IsConnected => true;
        public string ActiveAccountKey => "default";
        public int DownloadCalls => Volatile.Read(ref _downloadCalls);
        public ConcurrentQueue<(string RemoteId, string MimeType)> ExportCalls { get; } = new();
        public List<UploadRecord> UploadCalls { get; } = [];
        public List<FolderRecord> CreateFolderCalls { get; } = [];
        public List<MoveRecord> MoveCalls { get; } = [];
        public List<string> TrashCalls { get; } = [];

        public void AddRemoteFolder(string parentId, string id, string name)
        {
            lock (_lock)
            {
                var node = new RemoteDriveNode
                {
                    Id = id,
                    Name = name,
                    MimeType = "application/vnd.google-apps.folder",
                    IsFolder = true,
                    ModifiedTimeUtc = DateTimeOffset.UtcNow,
                    ParentIds = parentId == "shared" ? [] : [parentId],
                    WebViewLink = $"https://drive.google.com/drive/folders/{id}"
                };
                _nodesById[id] = node;
                if (parentId == "shared")
                {
                    _sharedIds.Add(id);
                }
            }
        }

        public void AddRemoteFile(
            string parentId,
            string id,
            string name,
            string mimeType,
            byte[] content,
            bool isWorkspaceDoc = false,
            byte[]? exportBytes = null,
            string? webViewLink = null)
        {
            lock (_lock)
            {
                var node = new RemoteDriveNode
                {
                    Id = id,
                    Name = name,
                    MimeType = mimeType,
                    IsFolder = false,
                    IsGoogleWorkspaceDoc = isWorkspaceDoc,
                    SizeBytes = isWorkspaceDoc ? 0 : content.Length,
                    ModifiedTimeUtc = DateTimeOffset.UtcNow,
                    ParentIds = parentId == "shared" ? [] : [parentId],
                    WebViewLink = webViewLink ?? $"https://drive.google.com/file/d/{id}/view"
                };
                _nodesById[id] = node;
                _contentById[id] = content;
                if (exportBytes is not null)
                {
                    _exportById[id] = exportBytes;
                }
                if (parentId == "shared")
                {
                    _sharedIds.Add(id);
                }
            }
        }

        public Task<DriveAccount> ConnectInteractiveAsync(string userKey = "default", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DriveAccount?> TryRestoreSessionAsync(string userKey = "default", CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(null);
        public Task<DriveAccount?> SwitchSessionAsync(string userKey, CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(null);
        public Task DisconnectAsync(string? userKey = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DriveAccount> GetAccountInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new DriveAccount { IsConnected = true });

        public Task<IReadOnlyList<RemoteDriveNode>> ListChildrenAsync(string parentFolderId = "root", bool foldersOnly = false, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                var list = _nodesById.Values
                    .Where(n => !n.Trashed && n.ParentIds.Contains(parentFolderId, StringComparer.Ordinal))
                    .Where(n => !foldersOnly || n.IsFolder)
                    .ToList();
                return Task.FromResult<IReadOnlyList<RemoteDriveNode>>(list);
            }
        }

        public Task<IReadOnlyList<RemoteDriveNode>> ListSharedWithMeAsync(int maxResults = 200, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                var list = _sharedIds
                    .Select(id => _nodesById.TryGetValue(id, out var n) ? n : null)
                    .Where(n => n is not null && !n.Trashed)
                    .Cast<RemoteDriveNode>()
                    .Take(maxResults)
                    .ToList();
                return Task.FromResult<IReadOnlyList<RemoteDriveNode>>(list);
            }
        }

        public Task<IReadOnlyList<RemoteDriveNode>> ListAllRemoteFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> ListStarredFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> ListTrashedFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> SearchRemoteFilesAsync(string query, int maxResults = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);

        public Task<RemoteDriveNode?> GetFileMetadataAsync(string remoteFileId, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                return Task.FromResult(_nodesById.TryGetValue(remoteFileId, out var node) ? node : null);
            }
        }

        public Task<RemoteDriveNode> CreateFolderAsync(string folderName, string parentFolderId, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                var id = $"rem-dir-{_nextId++}";
                var node = new RemoteDriveNode
                {
                    Id = id,
                    Name = folderName,
                    MimeType = "application/vnd.google-apps.folder",
                    IsFolder = true,
                    ModifiedTimeUtc = DateTimeOffset.UtcNow,
                    ParentIds = [parentFolderId],
                    WebViewLink = $"https://drive.google.com/drive/folders/{id}"
                };
                _nodesById[id] = node;
                CreateFolderCalls.Add(new FolderRecord(folderName, parentFolderId, id));
                return Task.FromResult(node);
            }
        }

        public Task<RemoteDriveNode> FindOrCreateFolderAsync(string folderName, string parentFolderId = "root", CancellationToken cancellationToken = default) =>
            CreateFolderAsync(folderName, parentFolderId, cancellationToken);

        public async Task<RemoteDriveNode> UploadFileAsync(
            string localFilePath,
            string parentFolderId,
            string? existingRemoteFileId = null,
            Action<long>? onBytesTransferred = null,
            CancellationToken cancellationToken = default)
        {
            var bytes = await File.ReadAllBytesAsync(localFilePath, cancellationToken);
            var fileName = Path.GetFileName(localFilePath);

            lock (_lock)
            {
                var remoteId = !string.IsNullOrWhiteSpace(existingRemoteFileId)
                    ? existingRemoteFileId
                    : $"rem-up-{_nextId++}";

                var node = new RemoteDriveNode
                {
                    Id = remoteId,
                    Name = fileName,
                    MimeType = "text/plain",
                    IsFolder = false,
                    SizeBytes = bytes.Length,
                    ModifiedTimeUtc = DateTimeOffset.UtcNow,
                    ParentIds = [parentFolderId],
                    WebViewLink = $"https://drive.google.com/file/d/{remoteId}/view"
                };

                _nodesById[remoteId] = node;
                _contentById[remoteId] = bytes;
                UploadCalls.Add(new UploadRecord(fileName, parentFolderId, existingRemoteFileId, remoteId));
                onBytesTransferred?.Invoke(bytes.Length);
                return node;
            }
        }

        public Task<RemoteDriveNode> MoveFileAsync(
            string remoteFileId,
            string? destinationParentFolderId = null,
            string? newName = null,
            CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (!_nodesById.TryGetValue(remoteFileId, out var node))
                {
                    throw new InvalidOperationException($"Unknown remote id: {remoteFileId}");
                }

                if (!string.IsNullOrWhiteSpace(destinationParentFolderId))
                {
                    node.ParentIds = [destinationParentFolderId];
                }

                if (!string.IsNullOrWhiteSpace(newName))
                {
                    node.Name = newName;
                }

                node.ModifiedTimeUtc = DateTimeOffset.UtcNow;
                MoveCalls.Add(new MoveRecord(remoteFileId, destinationParentFolderId, newName));
                return Task.FromResult(node);
            }
        }

        public async Task DownloadFileAsync(
            string remoteFileId,
            string destinationLocalPath,
            Action<long>? onBytesTransferred = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _downloadCalls);
            byte[] data;
            lock (_lock)
            {
                data = _contentById.TryGetValue(remoteFileId, out var found) ? found : [];
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationLocalPath)!);
            await File.WriteAllBytesAsync(destinationLocalPath, data, cancellationToken);
            onBytesTransferred?.Invoke(data.Length);
        }

        public async Task ExportFileAsync(
            string remoteFileId,
            string exportMimeType,
            string destinationLocalPath,
            Action<long>? onBytesTransferred = null,
            CancellationToken cancellationToken = default)
        {
            ExportCalls.Enqueue((remoteFileId, exportMimeType));
            byte[] data;
            lock (_lock)
            {
                data = _exportById.TryGetValue(remoteFileId, out var found) ? found : [];
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationLocalPath)!);
            await File.WriteAllBytesAsync(destinationLocalPath, data, cancellationToken);
            onBytesTransferred?.Invoke(data.Length);
        }

        public Task SetStarredAsync(string remoteFileId, bool starred, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task TrashFileAsync(string remoteFileId, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (_nodesById.TryGetValue(remoteFileId, out var node))
                {
                    node.Trashed = true;
                }
                TrashCalls.Add(remoteFileId);
            }
            return Task.CompletedTask;
        }

        public Task RestoreFileAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePermanentlyAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EmptyTrashAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

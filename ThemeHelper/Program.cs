// ThemeHelper - the restricted privileged helper for Prospero Themes.
//
// A restricted copy of DevProbe. It exists so the theme app never needs the general-purpose probe:
//
//   - LOOPBACK ONLY. The listener is bound to 127.0.0.1, never INADDR_ANY, so nothing off the console
//     can reach it. PayloadNetwork.Listen binds every address, so the socket is created here directly.
//   - FIXED PORT 9071, SINGLE INSTANCE. No SO_REUSEADDR, so a second copy fails to bind and exits
//     instead of silently sharing the port; the app pings first and only loads the helper when absent.
//   - CONFINED PATHS. Every path must lie inside one of the theme roots, /system_ex/vsh_asset/,
//     /user/appmeta/ or /mnt/rnps/apps/ (the mounts in Shared/AssetRoots.cs), the tile icons in
//     /system_ex/rnps/apps/ (firmware without the /mnt/rnps copies) or the app's own folder
//     /data/prospero-themes, with no "..", "//" or backslash. In a theme root WRITE may only create
//     "<target>.tmp", and RENAME may only move "<target>.tmp" onto "<target>", so the helper can replace a
//     theme asset atomically and do nothing else there.
//   - THE APP'S FOLDER. Where the app's sandbox has no /data (10.01 with OnionHEN), the app keeps its library,
//     backups and settings through the helper: inside /data/prospero-themes WRITE and RENAME take any name, and
//     MKDIR, UNLINK and a LIST of files and folders are allowed. Nowhere else.
//   - THE APP'S INSTALL FOLDER (v9). The app updates itself in place: inside "<scan root>/PPSA90210", where the scan root is
//     one of ShadowMountPlus's exact roots (/data/homebrew, /data/etaHEN/games, /mnt/ext0..1 and /mnt/usb0..7, bare or
//     below /homebrew or /etaHEN/games), STAT, READ, LIST and MKDIR are allowed, WRITE only creates "<file>.tmp" and RENAME only
//     moves "<file>.tmp" onto "<file>". The rules are HelperPaths (Shared/HelperPaths.cs), the same file the app and the tests
//     compile.
//   - AVATARS (v9). Inside /system_data/priv/cache/profile/0x<8 hex>/ the avatar and picture files only (HelperPaths.IsAvatarPath;
//     never version.json): STAT, READ, LIST, WRITE (.tmp, at most 1 MiB), RENAME of that .tmp, and DELETE. LIST of the profile
//     folder itself reports only its sub-folder names, so the app can find the 0x... folder.
//   - LEFTOVERS AND SPACE (v10). UNLINK also removes a "<file>.tmp" anywhere a WRITE may create one (a write that failed
//     half-way, issue #13), never any other file outside the app's folder. FREE answers the free space of the filesystem
//     that holds a confined path (statfs of its folder, in KiB), so the app can refuse a write that would not fit.
//   - IN PLACE (v11). PATCH <path> <offset> <len> overwrites a range of an EXISTING file of a theme root (not the app's folder,
//     not a ".tmp") with the <len> raw bytes that follow, for a restore on a filesystem with no room for the ".tmp" (issue #13).
//     The file is opened without O_CREAT and O_TRUNC and is never made longer: a range past its end is refused.
//   - SPARE SYSTEM COPY (v12). SPARE MOUNT mounts the copy of /system_ex the console does not use, READ-ONLY, at the fixed
//     folder /data/prospero-themes/spare, so the app can find originals there; SPARE UNMOUNT takes it away again. The device
//     is the other one of the two /system_ex names (HelperPaths.SpareSystemDevice), never an argument. A mount that is not
//     that device or not read-only is undone at once.
//   - NARROW COMMAND SET. PING, REMOUNT, STAT, FREE, READ, WRITE, PATCH, RENAME, LIST, MKDIR, UNLINK, DELETE, RESTARTSHELL, HEN, SPARE, QUIT.
//     There is no RMDIR, SOTEST, KILL or any other diagnostic command. HEN (v9) only says which HEN runs (one fixed stat).
//   - ONE PROCESS. RESTARTSHELL ends SceShellUI (the home screen) and nothing else, so it reloads the system
//     icons, tile icons and sounds a theme wrote; the system starts it again within about a second. It
//     then watches the restarted shell, and when it keeps crashing it copies the backups the app named back
//     over the theme files (see ServeRestartShell).
//
// Requests are ASCII lines terminated by '\n'. ReadLine consumes exactly one byte past the newline and
// never reads ahead, so a WRITE command's binary payload that follows its header line stays intact.
// Whole files are never buffered: READ and WRITE stream through one 32 KiB chunk, because the payload
// heap is only 16 MB.
//
// Diagnostics go over the socket, not to klog (see DevProbe's note: kern.msgbuf is not readable here).

using System;
using System.Runtime.InteropServices;
using PayloadCommon;
using ProsperoThemes.Shared;
using SharpProspero.Interop.Kernel;
using SharpProspero.Interop.Posix;
using SharpProspero.Payload;
using SharpProspero.Payload.IO;
using SharpProspero.Payload.Net;

namespace ThemeHelper;

internal static unsafe class Program
{
    private const ushort Port = 9071;
    private const int Backlog = 4;
    private const int MaxLine = 512;
    private const int MaxPath = 256;
    private const int StreamChunk = 32768;

    // 127.0.0.1 as the uint PosixSocket expects: address octets in network order, first octet in the
    // lowest byte. Matches PayloadNetwork.Connect's packing of (a, b, c, d).
    private const uint LoopbackAddress = 127u | (0u << 8) | (0u << 16) | (1u << 24);

    // The only trees the helper may touch, mirroring AssetRoots' mounts.
    private const string VshAssetPrefix = "/system_ex/vsh_asset/";
    private const string AppMetaPrefix = "/user/appmeta/";
    private const string RnpsPrefix = "/mnt/rnps/apps/";
    // The shipped React Native apps (AssetRoots.ShippedRnpsMount): only their icon0.png, see IsShippedTileIcon.
    private const string ShippedRnpsPrefix = "/system_ex/rnps/apps/";
    private const string UserAppPrefix = "/user/app/";
    // The app's own folder; the helper manages it only for an app that cannot reach /data itself.
    private const string DataRoot = "/data/prospero-themes";
    private const string DataPrefix = DataRoot + "/";
    // The largest file the helper writes: the icon container (Sce.PlayStation.PUI_UI3.rco), 39 MB on 13.00 and
    // about 100 MB before it, with room. WRITE streams through one chunk, so this is not a memory limit. The
    // app's ThemeApplier.MaxFileBytes is the same number.
    private const int MaxWrite = 160 * 1024 * 1024;
    // The most one PATCH overwrites; the app sends a file in pieces of at most 8 MiB, so this is only a bound.
    private const int MaxPatch = 32 * 1024 * 1024;

    // open(2) flags, as the unjail sample uses them on this platform.
    private const int OpenReadOnly = 0x0000;
    private const int OpenReadWrite = 0x0002;
    private const int OpenCreate = 0x0200;
    private const int OpenTruncate = 0x0400;
    private const ushort Mode666 = 0x1B6;

    // Syscall number not exposed by PayloadCrt on this revision (nmount), per the unjail sample.
    private const int SysNmount = 378;

    // Build tag announced on PING, so a client can tell which helper revision it is talking to.
    private const int BuildTag = 13;

    // /system_ex is remounted once per boot. A second MNT_UPDATE on the already writable mount was the
    // last thing before a console hang (2026-10-13), so it is not repeated: not within this helper's
    // lifetime, and not after another payload (DevProbe, an earlier helper) has remounted it.
    private static bool _remounted;

    [UnmanagedCallersOnly(EntryPoint = "__managed__Main")]
    public static int Main(void* args)
    {
        PayloadCrt.Klog("sp:themehelper:start\n\0"u8);

        int listener = ListenLoopback(Port, Backlog);
        if (listener < 0)
            return -1;
        UnmountSpare();   // left over when an earlier helper ended while it was mounted

        // Allocated once: stackalloc inside a loop is not released until the method returns.
        byte* line = stackalloc byte[MaxLine + 1];
        byte* scratch = stackalloc byte[StreamChunk];

        while (true)
        {
            int client = PayloadNetwork.Accept(listener);
            if (client < 0)
                continue;
            ClientTimeout.Apply(client);
            NoSigPipe(client);
            Serve(client, line, scratch);
            PayloadTcpServer.Close(client);
        }
    }

    /// <summary>
    /// Opens a listening socket bound to 127.0.0.1 only. Returns the descriptor, or -1 on failure.
    /// Mirrors PayloadNetwork.Listen apart from the bind address.
    /// </summary>
    private static int ListenLoopback(ushort port, int backlog)
    {
        int socket = PosixSocket.socket(PosixSocket.AfInet, PosixSocket.SockStream, 0);
        if (socket < 0)
            return -1;

        var address = new SockaddrIn
        {
            Length = 16,
            Family = (byte)PosixSocket.AfInet,
            Port = PosixSocket.HostToNetwork(port),
            Address = LoopbackAddress,
        };
        if (PosixSocket.bind(socket, &address, 16) < 0)
        {
            PosixSocket.close(socket);
            return -1;
        }
        if (PosixSocket.listen(socket, backlog) < 0)
        {
            PosixSocket.close(socket);
            return -1;
        }
        return socket;
    }

    private static void Serve(int client, byte* line, byte* scratch)
    {
        while (true)
        {
            int length = ReadLine(client, line, MaxLine);
            if (length <= 0)
                return;
            line[length] = 0;
            Trace(line, scratch, "sp:themehelper:> "u8);

            if (StartsWith(line, "PING"))
            {
                Send(client, "OK PONG "u8);
                SendInt(client, Port);
                Send(client, " v"u8);
                SendInt(client, BuildTag);
                Send(client, "\n"u8);
                continue;
            }

            if (StartsWith(line, "REMOUNT"))
            {
                int rc = 0;
                if (!_remounted && SystemExIsWritable())
                {
                    PayloadCrt.Klog("sp:themehelper:remount skipped, already rw\n\0"u8);
                    _remounted = true;
                }
                else if (!_remounted)
                {
                    rc = RemountSystemEx();
                    if (rc == 0) _remounted = true;
                }
                else PayloadCrt.Klog("sp:themehelper:remount skipped\n\0"u8);
                SendResult(client, "REMOUNT", "rc="u8, rc);
                continue;
            }

            if (StartsWith(line, "STAT "))
            {
                byte* path = AllowedPathFrom(line + 5, scratch);
                if (path == null) { Send(client, "ERR badpath\n"u8); continue; }

                SceKernelStat info = default;
                int rc = KernelFile.stat(path, &info);
                if (rc != 0)
                    rc = (int)PayloadCrt.Syscall(PayloadCrt.SYS_stat, (long)(nint)path, (long)(nint)(&info));
                if (rc != 0) { SendResult(client, "STAT", "rc="u8, rc); continue; }

                Send(client, "OK size="u8);
                SendInt(client, (int)info.Size);
                Send(client, "\n"u8);
                continue;
            }

            // FREE: the space left (KiB, for an unprivileged writer) on the filesystem of a confined path's folder.
            if (StartsWith(line, "FREE "))
            {
                byte* path = AllowedPathFrom(line + 5, scratch);
                if (path == null) { Send(client, "ERR badpath\n"u8); continue; }
                int slash = Length(path) - 1;
                while (slash > 0 && path[slash] != (byte)'/') slash--;
                if (slash > 0) path[slash] = 0;
                FreeBsdStatfs info = default;
                int rc = PayloadMount.statfs(path, &info);
                if (rc != 0) { SendResult(client, "FREE", "rc="u8, rc); continue; }
                long kib = info.f_bavail <= 0 ? 0 : (long)((ulong)info.f_bavail * info.f_bsize / 1024);
                Send(client, "OK free="u8);
                SendInt(client, kib > int.MaxValue ? int.MaxValue : (int)kib);
                Send(client, "\n"u8);
                continue;
            }

            if (StartsWith(line, "READ "))
            {
                byte* path = AllowedPathFrom(line + 5, scratch);
                if (path == null) { Send(client, "ERR badpath\n"u8); continue; }
                ServeRead(client, path, scratch);
                continue;
            }

            // A WRITE that is refused or does not complete ends the connection: its binary body follows the
            // header and must never be parsed as command lines.
            if (StartsWith(line, "WRITE "))
            {
                // header is "WRITE <path> <len>"
                byte* cursor = line + 6;
                while (*cursor != 0 && *cursor != (byte)' ') cursor++;
                if (*cursor != (byte)' ') { Send(client, "ERR badpath\n"u8); return; }
                *cursor = 0;
                int wanted = ParseInt(cursor + 1);
                byte* path = AllowedPathFrom(line + 6, scratch);
                if (path == null || !(EndsWithTmp(path) || IsDataPath(path)) || wanted < 0 || wanted > MaxWrite
                    || (wanted > HelperPaths.AvatarMaxBytes && IsAvatar(path)))
                {
                    Send(client, "ERR badpath\n"u8);
                    return;
                }
                if (!ServeWrite(client, path, wanted, scratch))
                    return;
                continue;
            }

            // PATCH: "PATCH <path> <offset> <len>", then <len> bytes. Only a file that exists in a theme root, never a ".tmp"
            // and never the app's folder. Like WRITE, a refused header ends the connection, so the body is never parsed as commands.
            if (StartsWith(line, "PATCH "))
            {
                byte* cursor = line + 6;
                while (*cursor != 0 && *cursor != (byte)' ') cursor++;
                if (*cursor != (byte)' ') { Send(client, "ERR badpath\n"u8); return; }
                *cursor = 0;
                byte* numbers = cursor + 1;
                byte* second = numbers;
                while (*second != 0 && *second != (byte)' ') second++;
                if (*second != (byte)' ') { Send(client, "ERR badpath\n"u8); return; }
                int offset = ParseInt(numbers);
                int wanted = ParseInt(second + 1);
                byte* path = ConfinedPathFrom(line + 6, scratch);
                if (path == null || IsDataPath(path) || EndsWithTmp(path) || offset < 0 || wanted <= 0 || wanted > MaxPatch)
                {
                    Send(client, "ERR badpath\n"u8);
                    return;
                }
                if (!ServePatch(client, path, offset, wanted, scratch))
                    return;
                continue;
            }

            // RENAME: "RENAME <from> <to>". Both paths must be confined. The from-path is terminated in
            // place inside the line buffer and the to-path is copied to scratch, which is what makes an
            // atomic tmp -> rename replacement possible.
            if (StartsWith(line, "RENAME "))
            {
                byte* cursor = line + 7;
                while (*cursor != 0 && *cursor != (byte)' ') cursor++;
                if (*cursor != (byte)' ') { Send(client, "ERR badpath\n"u8); continue; }
                *cursor = 0;
                byte* fromPath = line + 7;
                if (!IsAllowed(fromPath)) { Send(client, "ERR badpath\n"u8); continue; }
                byte* toPath = AllowedPathFrom(cursor + 1, scratch);
                bool inData = toPath != null && IsDataPath(fromPath) && IsDataPath(toPath);
                if (toPath == null || !(inData || IsTmpOf(fromPath, toPath))) { Send(client, "ERR badpath\n"u8); continue; }

                int rc = KernelFile.sceKernelRename(fromPath, toPath);
                if (rc != 0)
                    rc = (int)PayloadCrt.Syscall(PayloadCrt.SYS_rename, (long)(nint)fromPath, (long)(nint)toPath);
                SendResult(client, "RENAME", "rc="u8, rc);
                continue;
            }

            if (StartsWith(line, "LIST "))
            {
                ServeList(client, line + 5, scratch);
                continue;
            }

            // MKDIR: only in the app's own folder (also the folder itself). UNLINK: there, and a ".tmp" anywhere a WRITE may make one.
            if (StartsWith(line, "MKDIR "))
            {
                byte* path = PathFrom(line + 6, scratch);
                if (path == null || !(IsDataPath(path) || Equals(path, DataRoot) || IsInstall(path) || IsInstallFolder(path)))
                {
                    Send(client, "ERR badpath\n"u8);
                    continue;
                }
                int rc = KernelFile.sceKernelMkdir(path, 0x1FF);
                if (rc != 0 && rc != AlreadyExists)
                    rc = (int)PayloadCrt.Syscall(PayloadCrt.SYS_mkdir, (long)(nint)path, 0x1FF);
                if (rc == -EExist) rc = AlreadyExists;
                SendResult(client, "MKDIR", "rc="u8, rc);
                continue;
            }

            if (StartsWith(line, "UNLINK "))
            {
                byte* path = PathFrom(line + 7, scratch);
                if (path == null || !(IsDataPath(path) || IsAllowed(path) && EndsWithTmp(path))) { Send(client, "ERR badpath\n"u8); continue; }
                int rc = KernelFile.sceKernelUnlink(path);
                if (rc != 0)
                    rc = (int)PayloadCrt.Syscall(PayloadCrt.SYS_unlink, (long)(nint)path);
                SendResult(client, "UNLINK", "rc="u8, rc);
                continue;
            }

            // DELETE: an avatar file (or its .tmp) in a profile folder, and nothing else (UNLINK is for the app's folder).
            if (StartsWith(line, "DELETE "))
            {
                byte* path = PathFrom(line + 7, scratch);
                if (path == null || !IsAvatar(path)) { Send(client, "ERR badpath\n"u8); continue; }
                int rc = KernelFile.sceKernelUnlink(path);
                if (rc != 0)
                    rc = (int)PayloadCrt.Syscall(PayloadCrt.SYS_unlink, (long)(nint)path);
                SendResult(client, "DELETE", "rc="u8, rc);
                continue;
            }

            // "RESTARTSHELL <n>", then n lines "<backup> <target>". Like WRITE, a refused request ends the
            // connection, so its pair lines are never read as commands.
            if (StartsWith(line, "RESTARTSHELL "))
            {
                ServeRestartShell(client, ParseInt(line + 13), line, scratch);
                return;
            }

            // HEN: which HEN runs now. OnionHEN makes /system_tmp/onionhen/ready (and /system_tmp is cleared at boot), so the
            // folder means "running now". The app does not restart the home screen under OnionHEN. Read-only, no argument.
            if (StartsWith(line, "HEN"))
            {
                Send(client, PathExists("/system_tmp/onionhen/ready"u8, scratch) ? "OK HEN onionhen\n"u8 : "OK HEN none\n"u8);
                continue;
            }

            // SPARE: the /system_ex copy the console does not use, read-only at SpareFolder. No other argument.
            if (Equals(line, "SPARE MOUNT")) { SendResult(client, "SPARE", "rc="u8, MountSpare()); continue; }
            if (Equals(line, "SPARE UNMOUNT")) { SendResult(client, "SPARE", "rc="u8, UnmountSpare()); continue; }

            if (StartsWith(line, "QUIT"))
                return;

            Send(client, "ERR unknown\n"u8);
        }
    }

    /// <summary>True when a fixed path exists (a file or a folder). The path is copied into <paramref name="scratch"/> to be NUL-terminated.</summary>
    private static bool PathExists(ReadOnlySpan<byte> path, byte* scratch)
    {
        for (int i = 0; i < path.Length; i++) scratch[i] = path[i];
        scratch[path.Length] = 0;
        SceKernelStat info = default;
        return KernelFile.stat(scratch, &info) == 0
            || PayloadCrt.Syscall(PayloadCrt.SYS_stat, (long)(nint)scratch, (long)(nint)(&info)) == 0;
    }

    private static void ServeRead(int client, byte* path, byte* scratch)
    {
        int fd = KernelFile.sceKernelOpen(path, OpenReadOnly, 0);
        if (fd < 0)
            fd = (int)PayloadCrt.Syscall(PayloadCrt.SYS_open, (long)(nint)path, OpenReadOnly, 0);
        if (fd < 0) { SendResult(client, "READ", "rc="u8, fd); return; }

        SceKernelStat info = default;
        if (KernelFile.stat(path, &info) != 0)
            PayloadCrt.Syscall(PayloadCrt.SYS_stat, (long)(nint)path, (long)(nint)(&info));

        Send(client, "OK "u8);
        SendInt(client, (int)info.Size);
        Send(client, "\n"u8);

        long remaining = info.Size;
        while (remaining > 0)
        {
            int want = remaining > StreamChunk ? StreamChunk : (int)remaining;
            long got = KernelFile.sceKernelRead(fd, scratch, (nuint)want);
            if (got < 0)
                got = PayloadCrt.Syscall(PayloadCrt.SYS_read, fd, (long)(nint)scratch, want);
            if (got <= 0) break;
            if (!PayloadTcpServer.SendAll(client, scratch, (int)got)) break;
            remaining -= got;
        }

        KernelFile.sceKernelClose(fd);
    }

    /// <summary>
    /// Streams the body into the file; true when all of it was written. When the open or a write fails, the
    /// rest of the body (its length is checked against MaxWrite) is read and dropped, so the client can finish
    /// sending and still gets its answer. On false the caller ends the connection.
    /// </summary>
    private static bool ServeWrite(int client, byte* path, int wanted, byte* scratch)
    {
        int flags = OpenReadWrite | OpenCreate;
        if (wanted > 0) flags |= OpenTruncate;

        // The path lives in scratch, which carries the body from here on; a file in the install folder keeps its path in a
        // buffer of its own for the chmod after the write.
        ushort mode = HelperPaths.ModeAfterWrite(Span(path));
        byte* kept = stackalloc byte[MaxPath];
        if (mode != 0)
            for (int i = 0; i <= Length(path); i++) kept[i] = path[i];

        // A new file in the install folder is created executable at once (the chmod below only repairs what the umask or an
        // existing .tmp left); everything else keeps mode 0666.
        ushort createMode = mode != 0 ? mode : Mode666;
        int fd = KernelFile.sceKernelOpen(path, flags, createMode);
        if (fd < 0)
            fd = (int)PayloadCrt.Syscall(PayloadCrt.SYS_open, (long)(nint)path, flags, createMode);
        if (fd < 0)
        {
            Drain(client, wanted, scratch);
            SendResult(client, "WRITE", "rc="u8, fd);
            return false;
        }

        // The path lives in scratch, but open has already consumed it, so scratch can now carry data.
        int done = 0, received = 0;
        while (done < wanted)
        {
            int want = wanted - done > StreamChunk ? StreamChunk : wanted - done;
            int got = ReadExact(client, scratch, want);
            if (got <= 0) break;
            received += got;

            long wrote = KernelFile.sceKernelWrite(fd, scratch, (nuint)got);
            if (wrote < 0)
                wrote = PayloadCrt.Syscall(PayloadCrt.SYS_write, fd, (long)(nint)scratch, got);
            if (wrote <= 0) break;
            done += (int)wrote;
            if (wrote < got) break;
        }

        KernelFile.sceKernelClose(fd);
        if (received < wanted)
            Drain(client, wanted - received, scratch);
        // A file in the install folder must be executable for the console to start the app (mode 0777): the raw chmod
        // syscall, so nothing new is imported. A filesystem without chmod (an exFAT drive) is no failure as long as the file
        // is executable anyway (its owner's execute bit); otherwise the answer is "chmod=" instead of "wrote=", so the app
        // does not rename the file into place.
        if (done == wanted && mode != 0)
        {
            long rc = PayloadCrt.Syscall(SysChmod, (long)(nint)kept, mode);
            if (rc != 0)
            {
                SceKernelStat info = default;
                bool executable = (KernelFile.stat(kept, &info) == 0
                    || PayloadCrt.Syscall(PayloadCrt.SYS_stat, (long)(nint)kept, (long)(nint)(&info)) == 0) && (info.Mode & OwnerExecute) != 0;
                if (!executable) { SendResult(client, "WRITE", "chmod="u8, (int)rc); return false; }
            }
        }
        SendResult(client, "WRITE", "wrote="u8, done);
        return done == wanted;
    }

    // lseek(2) from the file's start, as a raw syscall like the other calls here that the helper does not import.
    private const int SeekSet = 0;
    // errno EINVAL as a negative result: a range that reaches past the end of the file.
    private const int InvalidRange = -22;

    /// <summary>
    /// Overwrites <paramref name="wanted"/> bytes of an existing file from <paramref name="offset"/>, streamed through
    /// the one chunk. The file is opened read-write without O_CREAT and O_TRUNC and its size is checked first, so it never
    /// grows or shrinks. A file that cannot be opened or a range past its end is answered with "PATCH rc=&lt;error&gt;"
    /// after the body is read and dropped. True when all of the body was received (the answer is sent either way); on
    /// false the caller ends the connection.
    /// </summary>
    private static bool ServePatch(int client, byte* path, int offset, int wanted, byte* scratch)
    {
        SceKernelStat info = default;
        int rc = KernelFile.stat(path, &info);
        if (rc != 0)
            rc = (int)PayloadCrt.Syscall(PayloadCrt.SYS_stat, (long)(nint)path, (long)(nint)(&info));
        if (rc != 0)
        {
            Drain(client, wanted, scratch);
            SendResult(client, "PATCH", "rc="u8, rc);
            return true;
        }
        if ((long)offset + wanted > info.Size)
        {
            Drain(client, wanted, scratch);
            SendResult(client, "PATCH", "rc="u8, InvalidRange);
            return true;
        }

        int fd = KernelFile.sceKernelOpen(path, OpenReadWrite, 0);
        if (fd < 0)
            fd = (int)PayloadCrt.Syscall(PayloadCrt.SYS_open, (long)(nint)path, OpenReadWrite, 0);
        if (fd < 0)
        {
            Drain(client, wanted, scratch);
            SendResult(client, "PATCH", "rc="u8, fd);
            return true;
        }
        long seek = offset == 0 ? 0 : PayloadCrt.Syscall(PayloadCrt.SYS_lseek, fd, offset, SeekSet);
        if (seek != offset)
        {
            KernelFile.sceKernelClose(fd);
            Drain(client, wanted, scratch);
            SendResult(client, "PATCH", "rc="u8, seek < 0 ? (int)seek : -1);
            return true;
        }

        // The path lives in scratch, but stat and open have consumed it, so scratch can now carry data.
        int done = 0, received = 0;
        while (done < wanted)
        {
            int want = wanted - done > StreamChunk ? StreamChunk : wanted - done;
            int got = ReadExact(client, scratch, want);
            if (got <= 0) break;
            received += got;

            long wrote = KernelFile.sceKernelWrite(fd, scratch, (nuint)got);
            if (wrote < 0)
                wrote = PayloadCrt.Syscall(PayloadCrt.SYS_write, fd, (long)(nint)scratch, got);
            if (wrote <= 0) break;
            done += (int)wrote;
            if (wrote < got) break;
        }

        KernelFile.sceKernelClose(fd);
        if (received < wanted)
            Drain(client, wanted - received, scratch);
        SendResult(client, "PATCH", "rc="u8, done == wanted ? 0 : -1);
        return done == wanted;
    }

    /// <summary>Reads and drops up to <paramref name="length"/> bytes, stopping early when the client does.</summary>
    private static void Drain(int client, int length, byte* scratch)
    {
        while (length > 0)
        {
            int got = ReadExact(client, scratch, length > StreamChunk ? StreamChunk : length);
            if (got <= 0) return;
            length -= got;
        }
    }

    // ---- home screen restart ----

    // FreeBSD kill(2), nanosleep(2) and __sysctl(2): raw syscalls, so the helper imports nothing new that a
    // firmware could fail to resolve.
    private const int SysChmod = 15;
    private const int OwnerExecute = 0x40;   // S_IXUSR
    private const int SysKill = 37;
    private const int SysNanosleep = 240;
    private const int SysSysctl = 202;
    private const int SigKill = 9;

    // struct kinfo_proc (FreeBSD 11, amd64), as DevProbe's PS reads it: the entry size is its first int.
    private const int KiPid = 72;
    private const int KiComm = 447;     // char[20]

    // At most this many backups come with a restart (the icon container and the tile icons of one theme).
    private const int MaxRestorePairs = 64;

    // Measured on 13.00 (2026-10-23): one kill gives exactly one new SceShellUI about a second later, and it
    // then runs steadily; three kills four seconds apart give three. A shell that crashes on its own after the
    // restart starts again a few times within the watch, or the system stops starting it.
    private const int WatchMilliseconds = 30_000;
    private const int PollMilliseconds = 500;
    private const int LoopRestarts = 3;
    private const int GoneMilliseconds = 15_000;

    // Allocated once: the process table is polled every half second during a watch, and the payload heap is small.
    private const int ProcTableBytes = 1024 * 1024;
    private static byte[]? _procTable;
    private static byte[]? _pairs;

    /// <summary>
    /// Ends SceShellUI and watches it come back. Before anything happens, every pair is checked: the backup must
    /// lie in the app's own folder and exist, the target in a theme root (not a .tmp). When the shell restarts
    /// <see cref="LoopRestarts"/> times or more on its own, or stays gone for <see cref="GoneMilliseconds"/>, each
    /// backup is copied back over its target (.tmp, then rename). The watch and the copies finish even when the app
    /// is gone. Answers "RESTARTSHELL restarts=&lt;n&gt; restored=&lt;k&gt;" (restarts counts every new shell, the
    /// first included) or "RESTARTSHELL rc=&lt;error&gt;".
    /// </summary>
    private static void ServeRestartShell(int client, int count, byte* line, byte* scratch)
    {
        if (count < 0 || count > MaxRestorePairs) { Send(client, "ERR badargs\n"u8); return; }
        _pairs ??= new byte[MaxRestorePairs * 2 * MaxPath];
        fixed (byte* pairs = _pairs)
        {
            for (int i = 0; i < count; i++)
            {
                int length = ReadLine(client, line, MaxLine);
                line[length] = 0;
                byte* cursor = line;
                while (*cursor != 0 && *cursor != (byte)' ') cursor++;
                if (*cursor != (byte)' ') { Send(client, "ERR badpath\n"u8); return; }
                *cursor = 0;
                byte* backup = PathFrom(line, pairs + 2 * i * MaxPath);
                byte* target = PathFrom(cursor + 1, pairs + (2 * i + 1) * MaxPath);
                if (backup == null || target == null || !IsDataPath(backup) || IsDataPath(target)
                    || !IsConfined(target) || EndsWithTmp(target))
                {
                    Send(client, "ERR badpath\n"u8);
                    return;
                }
                SceKernelStat info = default;
                if (KernelFile.stat(backup, &info) != 0
                    && PayloadCrt.Syscall(PayloadCrt.SYS_stat, (long)(nint)backup, (long)(nint)(&info)) != 0)
                {
                    Send(client, "ERR nobackup\n"u8);
                    return;
                }
            }

            int shell = ShellPid();
            if (shell <= 0) { SendResult(client, "RESTARTSHELL", "rc="u8, shell == 0 ? -1 : shell); return; }
            PayloadCrt.Klog("sp:themehelper:restart shell\n\0"u8);
            long rc = PayloadCrt.Syscall(SysKill, shell, SigKill);
            if (rc != 0) { SendResult(client, "RESTARTSHELL", "rc="u8, (int)rc); return; }

            int last = shell, restarts = 0, gone = 0;
            bool looping = false;
            for (int waited = 0; waited < WatchMilliseconds; waited += PollMilliseconds)
            {
                Sleep(PollMilliseconds);
                int now = ShellPid();
                if (now <= 0)
                {
                    gone += PollMilliseconds;
                    if (gone >= GoneMilliseconds) { looping = true; break; }
                    continue;
                }
                gone = 0;
                if (now == last) continue;
                last = now;
                if (++restarts >= LoopRestarts) { looping = true; break; }
            }

            int restored = 0;
            if (looping)
            {
                PayloadCrt.Klog("sp:themehelper:shell keeps crashing, restoring\n\0"u8);
                for (int i = 0; i < count; i++)
                    if (CopyBack(pairs + 2 * i * MaxPath, pairs + (2 * i + 1) * MaxPath, scratch)) restored++;
            }
            Send(client, "RESTARTSHELL restarts="u8);
            SendInt(client, restarts);
            Send(client, " restored="u8);
            SendInt(client, restored);
            Send(client, "\n"u8);
        }
    }

    /// <summary>The pid of SceShellUI, 0 when none runs, a negative number when the process table cannot be read.</summary>
    private static int ShellPid()
    {
        _procTable ??= new byte[ProcTableBytes];
        int* mib = stackalloc int[3];
        mib[0] = 1;     // CTL_KERN
        mib[1] = 14;    // KERN_PROC
        mib[2] = 8;     // KERN_PROC_PROC
        nuint size = ProcTableBytes;
        fixed (byte* table = _procTable)
        {
            if (PayloadCrt.Syscall(SysSysctl, (long)(nint)mib, 3, (long)(nint)table, (long)(nint)(&size), 0, 0) != 0)
                return -2;
            ReadOnlySpan<byte> name = "SceShellUI"u8;
            byte* entry = table, end = table + size;
            while (entry + KiComm + 20 <= end)
            {
                int structSize = *(int*)entry;
                if (structSize <= 0) break;
                bool match = entry[KiComm + name.Length] == 0;
                for (int k = 0; match && k < name.Length; k++)
                    if (entry[KiComm + k] != name[k]) match = false;
                if (match) return *(int*)(entry + KiPid);
                entry += structSize;
            }
        }
        return 0;
    }

    /// <summary>Copies <paramref name="backup"/> to "<paramref name="target"/>.tmp" and renames it over the target.</summary>
    private static bool CopyBack(byte* backup, byte* target, byte* scratch)
    {
        byte* tmp = stackalloc byte[MaxPath + 4];
        int n = Length(target);
        for (int i = 0; i < n; i++) tmp[i] = target[i];
        tmp[n] = (byte)'.'; tmp[n + 1] = (byte)'t'; tmp[n + 2] = (byte)'m'; tmp[n + 3] = (byte)'p'; tmp[n + 4] = 0;

        int from = KernelFile.sceKernelOpen(backup, OpenReadOnly, 0);
        if (from < 0) from = (int)PayloadCrt.Syscall(PayloadCrt.SYS_open, (long)(nint)backup, OpenReadOnly, 0);
        if (from < 0) return false;
        int flags = OpenReadWrite | OpenCreate | OpenTruncate;
        int to = KernelFile.sceKernelOpen(tmp, flags, Mode666);
        if (to < 0) to = (int)PayloadCrt.Syscall(PayloadCrt.SYS_open, (long)(nint)tmp, flags, Mode666);
        if (to < 0) { KernelFile.sceKernelClose(from); return false; }

        bool ok = true;
        while (true)
        {
            long got = KernelFile.sceKernelRead(from, scratch, StreamChunk);
            if (got < 0) got = PayloadCrt.Syscall(PayloadCrt.SYS_read, from, (long)(nint)scratch, StreamChunk);
            if (got == 0) break;
            if (got < 0) { ok = false; break; }
            long wrote = KernelFile.sceKernelWrite(to, scratch, (nuint)got);
            if (wrote < 0) wrote = PayloadCrt.Syscall(PayloadCrt.SYS_write, to, (long)(nint)scratch, got);
            if (wrote != got) { ok = false; break; }
        }
        KernelFile.sceKernelClose(from);
        KernelFile.sceKernelClose(to);
        if (!ok) return false;

        int rc = KernelFile.sceKernelRename(tmp, target);
        if (rc != 0) rc = (int)PayloadCrt.Syscall(PayloadCrt.SYS_rename, (long)(nint)tmp, (long)(nint)target);
        return rc == 0;
    }

    private static void Sleep(int milliseconds)
    {
        KernelTimespec time = new() { Seconds = milliseconds / 1000, Nanoseconds = milliseconds % 1000 * 1_000_000L };
        PayloadCrt.Syscall(SysNanosleep, (long)(nint)(&time), 0);
    }

    // SO_NOSIGPIPE: a reply to a client that went away (RESTARTSHELL answers after a 30 s watch) must fail, not
    // end the helper with SIGPIPE.
    private const int SoNoSigPipe = 0x0800;

    private static void NoSigPipe(int client)
    {
        int on = 1;
        PosixSocket.setsockopt(client, PosixSocket.SolSocket, SoNoSigPipe, &on, 4);
    }

    // MNT_RDONLY in statfs.f_flags.
    private const ulong MntReadOnly = 0x1;

    /// <summary>True when /system_ex is already mounted read-write; a failed statfs counts as not writable.</summary>
    private static bool SystemExIsWritable()
    {
        byte* path = stackalloc byte[] {
            (byte)'/', (byte)'s', (byte)'y', (byte)'s', (byte)'t', (byte)'e', (byte)'m', (byte)'_', (byte)'e', (byte)'x', 0 };
        FreeBsdStatfs info = default;
        return PayloadMount.statfs(path, &info) == 0 && (info.f_flags & MntReadOnly) == 0;
    }

    /// <summary>
    /// Remounts /system_ex read-write with the exfatfs option set the design specifies. Copied from
    /// DevProbe's RemountSystemEx: seven options as fourteen iovec entries, with async and ignoreacl as
    /// flag-style entries.
    /// </summary>
    private static int RemountSystemEx()
    {
        // The device it is mounted from: the console has two copies and may be using the other one. When that is refused, the
        // fixed name every version before v12 passed.
        FreeBsdStatfs now = default;
        fixed (byte* system = "/system_ex\0"u8)
            if (PayloadMount.statfs(system, &now) == 0 && !HelperPaths.SpareSystemDevice(Span(now.f_mntfromname)).IsEmpty
                && RemountSystemEx(Span(now.f_mntfromname)) == 0) return 0;
        return RemountSystemEx("/dev/ssd0.system_ex"u8);
    }

    private static int RemountSystemEx(ReadOnlySpan<byte> active)
    {
        FreeBsdIovec* iov = stackalloc FreeBsdIovec[14];

        byte* kFstype = stackalloc byte[] { (byte)'f', (byte)'s', (byte)'t', (byte)'y', (byte)'p', (byte)'e', 0 };
        byte* vExfatfs = stackalloc byte[] { (byte)'e', (byte)'x', (byte)'f', (byte)'a', (byte)'t', (byte)'f', (byte)'s', 0 };
        byte* kFrom = stackalloc byte[] { (byte)'f', (byte)'r', (byte)'o', (byte)'m', 0 };
        byte* vDevice = stackalloc byte[32];
        for (int i = 0; i < active.Length; i++) vDevice[i] = active[i];
        vDevice[active.Length] = 0;
        byte* kFspath = stackalloc byte[] { (byte)'f', (byte)'s', (byte)'p', (byte)'a', (byte)'t', (byte)'h', 0 };
        byte* vSystemEx = stackalloc byte[] {
            (byte)'/', (byte)'s', (byte)'y', (byte)'s', (byte)'t', (byte)'e', (byte)'m', (byte)'_', (byte)'e', (byte)'x', 0 };
        byte* kLarge = stackalloc byte[] { (byte)'l', (byte)'a', (byte)'r', (byte)'g', (byte)'e', 0 };
        byte* vYes = stackalloc byte[] { (byte)'y', (byte)'e', (byte)'s', 0 };
        byte* kTimezone = stackalloc byte[] { (byte)'t', (byte)'i', (byte)'m', (byte)'e', (byte)'z', (byte)'o', (byte)'n', (byte)'e', 0 };
        byte* vStatic = stackalloc byte[] { (byte)'s', (byte)'t', (byte)'a', (byte)'t', (byte)'i', (byte)'c', 0 };
        byte* kAsync = stackalloc byte[] { (byte)'a', (byte)'s', (byte)'y', (byte)'n', (byte)'c', 0 };
        byte* kIgnoreacl = stackalloc byte[] { (byte)'i', (byte)'g', (byte)'n', (byte)'o', (byte)'r', (byte)'e', (byte)'a', (byte)'c', (byte)'l', 0 };

        PayloadMount.SetIovecPair(&iov[0], kFstype, 7, vExfatfs, 8);
        PayloadMount.SetIovecPair(&iov[2], kFrom, 5, vDevice, active.Length + 1);
        PayloadMount.SetIovecPair(&iov[4], kFspath, 7, vSystemEx, 11);
        PayloadMount.SetIovecPair(&iov[6], kLarge, 6, vYes, 4);
        PayloadMount.SetIovecPair(&iov[8], kTimezone, 9, vStatic, 7);
        PayloadMount.SetIovecFlag(&iov[10], kAsync, 6);
        PayloadMount.SetIovecFlag(&iov[12], kIgnoreacl, 10);

        int rc = PayloadMount.nmount(iov, 14, PayloadMount.MntUpdate);
        if (rc != 0)
            rc = (int)PayloadCrt.Syscall(SysNmount, (long)(nint)iov, 14, PayloadMount.MntUpdate);

        // EBUSY means the mount already carries exactly these parameters, which is the desired state.
        if (rc == -16) rc = 0;
        return rc;
    }

    // ---- the spare system copy (v12) ----

    private static ReadOnlySpan<byte> SpareFolder => "/data/prospero-themes/spare\0"u8;
    private const int NoSuchDevice = -19, IoError = -5;

    /// <summary>
    /// Mounts the unused copy of /system_ex read-only at <see cref="SpareFolder"/>. 0 when it is there and checked: from the
    /// device meant, at that folder, read-only, and not the filesystem /system_ex is.
    /// </summary>
    private static int MountSpare()
    {
        int rc = UnmountSpare();
        if (rc != 0) return rc;
        FreeBsdStatfs info = default;
        fixed (byte* system = "/system_ex\0"u8)
            if (PayloadMount.statfs(system, &info) != 0 || !Equals(info.f_mntonname, "/system_ex")) return NoSuchDevice;
        ReadOnlySpan<byte> spare = HelperPaths.SpareSystemDevice(Span(info.f_mntfromname));
        if (spare.IsEmpty) return NoSuchDevice;
        ulong used = *(ulong*)info.f_fsid;
        byte* device = stackalloc byte[64];
        for (int i = 0; i < spare.Length; i++) device[i] = spare[i];
        device[spare.Length] = 0;

        fixed (byte* at = SpareFolder)
        {
            KernelFile.sceKernelMkdir(at, 0x1FF);
            rc = PayloadMount.NmountExfat(device, at);
            if (rc != 0) { PayloadCrt.Syscall(PayloadCrt.SYS_rmdir, (long)(nint)at); return rc; }
            if (SpareIsMounted(&info) && (info.f_flags & MntReadOnly) != 0 && Span(info.f_mntfromname).SequenceEqual(spare)
                && (used == 0 || *(ulong*)info.f_fsid != used)) return 0;   // 0: the kernel does not say
        }
        UnmountSpare();
        return IoError;
    }

    /// <summary>Takes the spare copy away and removes its (then empty) folder. 0 also when it was not mounted.</summary>
    private static int UnmountSpare()
    {
        FreeBsdStatfs info = default;
        fixed (byte* at = SpareFolder)
        {
            if (SpareIsMounted(&info))
            {
                int rc = PayloadMount.unmount(at, 0);
                if (rc != 0) rc = PayloadMount.unmount(at, PayloadMount.MntForce);
                if (rc != 0) return rc;
            }
            PayloadCrt.Syscall(PayloadCrt.SYS_rmdir, (long)(nint)at);
        }
        return 0;
    }

    /// <summary>Whether something is mounted exactly at <see cref="SpareFolder"/>; <paramref name="info"/> then says what.</summary>
    private static bool SpareIsMounted(FreeBsdStatfs* info)
    {
        fixed (byte* at = SpareFolder)
            return PayloadMount.statfs(at, info) == 0 && Equals(info->f_mntonname, "/data/prospero-themes/spare");
    }

    /// <summary>Writes "prefix + line" to the kernel log, so a hang shows which request was in flight.</summary>
    private static void Trace(byte* line, byte* scratch, ReadOnlySpan<byte> prefix)
    {
        int n = 0;
        foreach (byte b in prefix) scratch[n++] = b;
        for (int i = 0; line[i] != 0 && n < 200; i++) scratch[n++] = line[i];
        scratch[n++] = (byte)'\n';
        scratch[n] = 0;
        PayloadCrt.Klog(scratch);
    }

    // ---- confinement ----

    /// <summary>
    /// True when a NUL-terminated path lies strictly inside one of the theme roots and contains no "..",
    /// "//" or backslash.
    /// </summary>
    private static bool IsConfined(byte* path)
    {
        if (IsDataPath(path)) return true;
        int prefix = StartsWith(path, VshAssetPrefix) ? VshAssetPrefix.Length
            : StartsWith(path, AppMetaPrefix) ? AppMetaPrefix.Length
            : StartsWith(path, RnpsPrefix) ? RnpsPrefix.Length
            : StartsWith(path, ShippedRnpsPrefix) && IsShippedTileIcon(path) ? ShippedRnpsPrefix.Length
            : StartsWith(path, UserAppPrefix) && HelperPaths.IsTitlePicture(Span(path)) ? UserAppPrefix.Length : -1;
        if (prefix < 0 || path[prefix] == 0) return false;
        for (int i = 0; path[i] != 0; i++)
        {
            if (i >= MaxPath - 1) return false;
            if (path[i] == (byte)'\\') return false;
            if (path[i] == (byte)'.' && path[i + 1] == (byte)'.') return false;
            if (path[i] == (byte)'/' && path[i + 1] == (byte)'/') return false;
        }
        return true;
    }

    // sceKernelMkdir's "already exists", and EEXIST from the raw syscall.
    private const int AlreadyExists = unchecked((int)0x80020011);
    private const int EExist = 17;

    /// <summary>
    /// True when a NUL-terminated path lies strictly inside the app's own folder and contains no "..", "//" or
    /// backslash.
    /// </summary>
    private static bool IsDataPath(byte* path)
    {
        if (!StartsWith(path, DataPrefix) || path[DataPrefix.Length] == 0) return false;
        for (int i = 0; path[i] != 0; i++)
        {
            if (i >= MaxPath - 1) return false;
            if (path[i] == (byte)'\\') return false;
            if (path[i] == (byte)'.' && path[i + 1] == (byte)'.') return false;
            if (path[i] == (byte)'/' && path[i + 1] == (byte)'/') return false;
        }
        return true;
    }

    /// <summary>
    /// Under /system_ex/rnps/apps, next to the firmware's signed app bundles, the helper touches only tile icons: paths
    /// that end in "/icon0.png" (or its ".tmp").
    /// </summary>
    private static bool IsShippedTileIcon(byte* path)
    {
        int end = Length(path);
        if (end > 4 && path[end - 4] == (byte)'.' && path[end - 3] == (byte)'t' && path[end - 2] == (byte)'m'
            && path[end - 1] == (byte)'p')
            end -= 4;
        ReadOnlySpan<byte> tail = "/icon0.png"u8;
        if (end < ShippedRnpsPrefix.Length + tail.Length) return false;
        for (int k = 0; k < tail.Length; k++)
            if (path[end - tail.Length + k] != tail[k]) return false;
        return true;
    }

    /// <summary>
    /// LIST is allowed for two theme-root folders and the folder of all profiles, where it only reports the sub-folder
    /// names (the title ids that may carry an entry background; the user ids), and for folders in the app's own folder, in
    /// the install folder and in a profile folder, where it reports sub-folders as "D name" and files as "F name".
    /// </summary>
    private static void ServeList(int client, byte* path, byte* scratch)
    {
        // Files are listed for the app's folder, the install folder and a profile folder; the folder of all profiles lists
        // only its sub-folders, like the two theme-root folders.
        bool data = IsDataPath(path) || Equals(path, DataRoot) || IsInstall(path) || IsInstallFolder(path) || HelperPaths.IsAvatarFolder(Span(path));
        if (!(data || IsProfileRoot(path) || Equals(path, UserAppPrefix) || Equals(path, AppMetaPrefix))) { Send(client, "ERR badpath\n"u8); return; }
        void* dir = PayloadFileSystem.opendir(path);
        if (dir == null) { Send(client, "ERR opendir\n"u8); return; }
        Send(client, "OK\n"u8);
        int pathLength = Length(path);
        int emptyRun = 0;   // a missing folder can yield empty names forever; see DevProbe's ServeList
        while (true)
        {
            FreeBsdDirent* entry = PayloadFileSystem.readdir(dir);
            if (entry == null) break;
            byte namlen = entry->d_namlen;
            if (namlen == 0) { if (++emptyRun > 8) break; continue; }
            emptyRun = 0;
            if (entry->d_name[0] == (byte)'.') continue;
            uint type = entry->d_type;
            if (type != PayloadFileSystem.DT_DIR && type != PayloadFileSystem.DT_REG)
            {
                // Some file systems leave the kind out of a directory record: ask stat for the child path.
                int at = pathLength;
                if (at >= MaxPath - 2) continue;
                for (int i = 0; i < at; i++) scratch[i] = path[i];
                if (at == 0 || scratch[at - 1] != (byte)'/') scratch[at++] = (byte)'/';
                if (at + namlen >= MaxPath) continue;
                for (int i = 0; i < namlen; i++) scratch[at + i] = entry->d_name[i];
                scratch[at + namlen] = 0;
                SceKernelStat info = default;
                if (KernelFile.stat(scratch, &info) != 0
                    && PayloadCrt.Syscall(PayloadCrt.SYS_stat, (long)(nint)scratch, (long)(nint)(&info)) != 0) continue;
                type = (uint)((info.Mode & KernelFile.FileTypeMask) >> 12);
            }
            if (type == PayloadFileSystem.DT_DIR) Send(client, "D "u8);
            else if (data && type == PayloadFileSystem.DT_REG) Send(client, "F "u8);
            else continue;
            PayloadTcpServer.SendAll(client, entry->d_name, namlen);
            Send(client, "\n"u8);
        }
        PayloadFileSystem.closedir(dir);
        Send(client, "END\n"u8);
    }

    private static bool Equals(byte* text, string expected)
    {
        int i = 0;
        for (; i < expected.Length; i++)
            if (text[i] != (byte)expected[i]) return false;
        return text[i] == 0;
    }

    private static int Length(byte* text)
    {
        int n = 0;
        while (text[n] != 0) n++;
        return n;
    }

    /// <summary>True when the path ends in ".tmp" with something before it.</summary>
    private static bool EndsWithTmp(byte* path)
    {
        int n = Length(path);
        return n > 4 && path[n - 4] == (byte)'.' && path[n - 3] == (byte)'t' && path[n - 2] == (byte)'m' && path[n - 1] == (byte)'p';
    }

    /// <summary>True when <paramref name="from"/> is exactly <paramref name="to"/> followed by ".tmp".</summary>
    private static bool IsTmpOf(byte* from, byte* to)
    {
        int n = Length(to);
        if (Length(from) != n + 4 || !EndsWithTmp(from)) return false;
        for (int i = 0; i < n; i++)
            if (from[i] != to[i]) return false;
        return true;
    }

    /// <summary>
    /// Copies a NUL-terminated path out of the line into scratch and returns it only if it is confined.
    /// </summary>
    private static byte* ConfinedPathFrom(byte* source, byte* scratch)
    {
        byte* path = PathFrom(source, scratch);
        if (path == null) return null;
        return IsConfined(path) ? path : null;
    }

    /// <summary>
    /// A path for STAT, READ, WRITE and RENAME: a theme root or the app's folder (<see cref="IsConfined"/>), a file in the
    /// install folder or one of the avatar files. RESTARTSHELL keeps using <see cref="IsConfined"/> alone.
    /// </summary>
    private static byte* AllowedPathFrom(byte* source, byte* scratch)
    {
        byte* path = PathFrom(source, scratch);
        if (path == null) return null;
        return IsAllowed(path) ? path : null;
    }

    private static bool IsAllowed(byte* path) => IsConfined(path) || IsInstall(path) || IsAvatar(path);

    private static ReadOnlySpan<byte> Span(byte* path) => new(path, Length(path));
    private static bool IsInstall(byte* path) => HelperPaths.IsInstallPath(Span(path));
    private static bool IsInstallFolder(byte* path) => HelperPaths.IsInstallFolder(Span(path));
    private static bool IsAvatar(byte* path) => HelperPaths.IsAvatarPath(Span(path));
    private static bool IsProfileRoot(byte* path) => HelperPaths.IsProfileRoot(Span(path));

    // ---- socket helpers ----

    /// <summary>Reads one '\n'-terminated line, consuming exactly one byte past the newline.</summary>
    private static int ReadLine(int client, byte* buffer, int max)
    {
        int count = 0;
        while (count < max)
        {
            byte one;
            long got = PayloadNetwork.Receive(client, new Span<byte>(&one, 1));
            if (got <= 0) return count;
            if (one == (byte)'\n') return count;
            if (one == (byte)'\r') continue;
            buffer[count++] = one;
        }
        return count;
    }

    private static int ReadExact(int client, byte* buffer, int length)
    {
        int total = 0;
        while (total < length)
        {
            long got = PayloadNetwork.Receive(client, new Span<byte>(buffer + total, length - total));
            if (got <= 0) break;
            total += (int)got;
        }
        return total;
    }

    private static void Send(int client, ReadOnlySpan<byte> data) => PayloadTcpServer.SendAll(client, data);

    private static void SendInt(int client, int value)
    {
        byte* digits = stackalloc byte[12];
        int count = 0;
        bool negative = value < 0;
        if (negative) value = -value;
        if (value == 0) digits[count++] = (byte)'0';
        else while (value > 0) { digits[count++] = (byte)('0' + (value % 10)); value /= 10; }
        if (negative) Send(client, "-"u8);
        for (int i = count - 1; i >= 0; i--)
            PayloadTcpServer.SendAll(client, digits + i, 1);
    }

    private static void SendResult(int client, string name, ReadOnlySpan<byte> field, int value)
    {
        foreach (char c in name) { byte b = (byte)c; PayloadTcpServer.SendAll(client, &b, 1); }
        Send(client, " "u8);
        Send(client, field);
        SendInt(client, value);
        Send(client, "\n"u8);
    }

    // ---- text helpers ----

    private static bool StartsWith(byte* line, string prefix)
    {
        for (int i = 0; i < prefix.Length; i++)
        {
            if (line[i] != (byte)prefix[i]) return false;
        }
        return true;
    }

    /// <summary>Copies a NUL-terminated path out of the line into a scratch buffer.</summary>
    private static byte* PathFrom(byte* source, byte* scratch)
    {
        if (*source == 0) return null;
        int i = 0;
        while (source[i] != 0)
        {
            if (i >= MaxPath - 1) return null;   // too long: refuse rather than truncate
            scratch[i] = source[i];
            i++;
        }
        scratch[i] = 0;
        return i == 0 ? null : scratch;
    }

    private static int ParseInt(byte* text)
    {
        int value = 0;
        bool any = false;
        while (*text >= (byte)'0' && *text <= (byte)'9')
        {
            if (value > (int.MaxValue - 9) / 10) return -1;   // too large: refuse rather than wrap
            value = value * 10 + (*text - (byte)'0');
            text++;
            any = true;
        }
        return any ? value : -1;
    }
}

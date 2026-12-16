using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>按本机登记的请求编号读取原始帧，或在显式授权的归档主机上组装助手请求。</summary>
public sealed class SshFrameArchive(string indexDirectory, string config, string host, string root) : IFrameArchive, IDisposable
{
    /// <summary>单独选择的网关与模型；普通归档没有代理。</summary>
    private AdvisorFrameRelay? _relay;

    /// <summary>只有明确授权的目标能使用此通道。</summary>
    internal AdvisorFrameRelay? RelayFor(SupervisorSettings settings) =>
        _relay?.Matches(settings) == true ? _relay : null;

    /// <summary>无密钥的机器本地配置，避免 Windows 提权后丢失启动器进程环境。</summary>
    private sealed record Profile(string Config, string Host, string Root, string BaseUrl, string Model,
        string? SpatialRoot = null, string? SpatialPython = null);

    /// <summary>启动参数只能选择预先设置的配置，不能指定文件、主机或网关。</summary>
    public static SshFrameArchive FromRelayProfile(string supervisorDirectory)
    {
        var file = Path.Combine(supervisorDirectory, "FrameRelay.json");
        if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Invalid relay profile");
        var p = JsonSerializer.Deserialize<Profile>(File.ReadAllBytes(file), AdvisorTools.Json);
        if (p is null || !SupervisorSettings.ValidEndpoint(p.BaseUrl) || string.IsNullOrWhiteSpace(p.Model))
            throw new InvalidDataException("Invalid relay destination");
        var archive = Create(Path.Combine(supervisorDirectory, "FrameIndex"), p.Host, p.Root, p.Config)
            ?? throw new InvalidDataException("Invalid archive connection");
        archive._relay = new AdvisorFrameRelay(archive.StartInfo, p.Root, p.BaseUrl.Trim().TrimEnd('/'), p.Model.Trim(),
            p.SpatialRoot, p.SpatialPython);
        return archive;
    }

    /// <summary>未配置的普通安装不尝试连接 SSH。主机和路径均由启动器指定。</summary>
    public static SshFrameArchive? FromLauncher(string directory) => Create(directory,
        Environment.GetEnvironmentVariable("LUMINEDESK_ARCHIVE_HOST"),
        Environment.GetEnvironmentVariable("LUMINEDESK_ARCHIVE_ROOT"),
        Environment.GetEnvironmentVariable("LUMINEDESK_ARCHIVE_SSH_CONFIG"));

    /// <summary>两种入口共享路径和主机别名校验。</summary>
    private static SshFrameArchive? Create(string directory, string? target, string? folder, string? file)
    {
        if (string.IsNullOrEmpty(target) || !Regex.IsMatch(target, @"\A[a-zA-Z0-9][a-zA-Z0-9_.-]*\z") ||
            string.IsNullOrEmpty(folder) || !folder.StartsWith('/') ||
            string.IsNullOrEmpty(file) || !Path.IsPathFullyQualified(file) || !File.Exists(file)) return null;
        return new(directory, file, target, folder);
    }

    /// <summary>索引仅含帧号与请求编号，文件名只能由有效的运行标识构成。</summary>
    private string PathFor(Guid run) => Path.Combine(indexDirectory, $"{run:N}.idx");

    /// <inheritdoc />
    public void Index(Guid run, int frameId, Guid requestId)
    {
        if (frameId < 1 || run == Guid.Empty || requestId == Guid.Empty) return;
        Directory.CreateDirectory(indexDirectory);
        File.AppendAllText(PathFor(run), FormattableString.Invariant($"{frameId} {requestId:N}\n"));
    }

    /// <summary>与写入线程共享只读快照。只认可精确匹配，编号冲突按缺失处理。</summary>
    internal Dictionary<Guid, int> Resolve(Guid run, int[] ids, CancellationToken token)
    {
        var path = PathFor(run);
        if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return [];
        var wanted = ids.ToHashSet();
        var rows = new Dictionary<int, Guid>();
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            var separator = line.IndexOf(' ');
            if (separator < 1 || !int.TryParse(line.AsSpan(0, separator), out var id) || !wanted.Contains(id) ||
                !Guid.TryParseExact(line.AsSpan(separator + 1), "N", out var request)) continue;
            if (rows.TryGetValue(id, out var other) && other != request) rows[id] = Guid.Empty;
            else rows[id] = request;
        }
        return rows.Where(p => p.Value != Guid.Empty).GroupBy(p => p.Value)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Key);
    }

    /// <summary>固定的只读程序从索引定位文件，核对目录、序号、长度与 SHA-256。归档内的路径不能直接打开。</summary>
    private const string Reader = """
        import os, pathlib, hashlib, base64, json, re, sys
        root=pathlib.Path(request['root'])
        wanted=set(request['ids'])
        def private(p):
            return not p.is_symlink() and p.stat().st_uid==os.getuid() and not p.stat().st_mode & 0o077
        if not root.is_dir() or not private(root): sys.exit(1)
        for session in sorted(root.iterdir(),reverse=True):
            if not wanted: break
            if not re.fullmatch(r'[0-9]{8}T[0-9]{6}Z-[0-9a-f]{12}',session.name): continue
            index=session/'frames.jsonl'
            if not private(session) or not index.is_file() or not private(index): continue
            with index.open('rb') as rows:
                for line in rows:
                    if not wanted: break
                    try:
                        item=json.loads(line)
                        rid=item['request_id']
                        if rid not in wanted: continue
                        seq=int(item['seq'])
                        if seq<1 or seq>999999999: continue
                        rel='%06d/%09d.jpg'%((seq-1)//1000,seq)
                        if rel!=item['file']: continue
                        p=session/rel
                        if not private(p.parent) or not private(p) or not p.is_file(): continue
                        if not 4<=p.stat().st_size==item['bytes']<=8388608: continue
                        data=p.read_bytes()
                        if hashlib.sha256(data).hexdigest()!=item['sha256']: continue
                        print(rid,base64.b64encode(data).decode('ascii'))
                        wanted.remove(rid)
                    except (OSError,ValueError,KeyError,TypeError): continue
        """;

    /// <summary>固定的系统 SSH，禁用交互和端口转发。命令行不含密钥、帧号或模型请求。</summary>
    private ProcessStartInfo StartInfo(string command)
    {
        var ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        var start = new ProcessStartInfo(ssh)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false, true),
        };
        foreach (var arg in new[] { "-F", config, "-T", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "ConnectTimeout=8", "-o", "ClearAllForwardings=yes", "-o", "ForwardAgent=no",
            "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3", host, command })
            start.ArgumentList.Add(arg);
        return start;
    }

    /// <summary>在独立进程中批量读图。关闭交互和转发，沿用已验证的主机密钥。超时或取消会回收进程。</summary>
    public async Task<IReadOnlyDictionary<int, byte[]>> ReadAsync(Guid run, int[] frameIds, CancellationToken token)
    {
        var result = new Dictionary<int, byte[]>();
        var map = Resolve(run, frameIds, token);
        if (map.Count == 0) return result;
        var start = StartInfo("python3 -I -B -");
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { root, ids = map.Keys.Select(id => id.ToString("N")) });
        var program = $"import json, base64\nrequest=json.loads(base64.b64decode('{Convert.ToBase64String(payload)}'))\n" + Reader;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var process = Process.Start(start) ?? throw new IOException("SSH did not start");
        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            await process.StandardInput.WriteLineAsync(program.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
            while (await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.Length < 34 || line[32] != ' ' || !Guid.TryParseExact(line.AsSpan(0, 32), "N", out var rid) ||
                    !map.TryGetValue(rid, out var id)) continue;
                var jpeg = Convert.FromBase64String(line[33..]);
                if (jpeg is [0xff, 0xd8, .., 0xff, 0xd9]) result.TryAdd(id, jpeg);
            }
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException("Archive unavailable");
            return result;
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _relay?.Dispose();
}

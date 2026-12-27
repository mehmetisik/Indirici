using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Indirici.Core;

// Tarayıcı köprüsü (Chrome/Edge "Native Messaging" sunucusu).
// Tarayıcı her mesaj için bu programı başlatır: stdin'den bir mesaj okur, masaüstü uygulamasına
// iletir, yanıtı stdout'a yazar ve kapanır. Mesaj biçimi: 4 bayt uzunluk + UTF-8 JSON.

var stdin = Console.OpenStandardInput();
var stdout = Console.OpenStandardOutput();

JsonObject? request;
try
{
    request = await ReadMessageAsync(stdin);
}
catch
{
    return 1;
}
if (request is null) return 0;

JsonObject reply;
try
{
    reply = await HandleAsync(request);
}
catch (Exception ex)
{
    reply = Ipc.Error(ex.Message);
}

await WriteMessageAsync(stdout, reply);
return 0;

static async Task<JsonObject> HandleAsync(JsonObject request)
{
    var type = request["type"]?.GetValue<string>();
    var response = await Ipc.SendAsync(request, connectTimeoutMs: 300);
    if (response is not null) return response;

    // Uygulama çalışmıyor.
    if (type == "ping")
        return new JsonObject { ["ok"] = true, ["app"] = false, ["version"] = Ipc.Version };

    var exe = Path.Combine(AppContext.BaseDirectory, "Indirici.exe");
    if (!File.Exists(exe))
        return Ipc.Error("İndirici uygulaması bulunamadı: " + exe);

    LaunchDetached(exe);
    response = await Ipc.SendAsync(request, connectTimeoutMs: 15000);
    return response ?? Ipc.Error("İndirici uygulaması başlatılamadı.");
}

static async Task<JsonObject?> ReadMessageAsync(Stream input)
{
    var header = new byte[4];
    if (!await ReadExactAsync(input, header)) return null;
    int length = BinaryPrimitives.ReadInt32LittleEndian(header);
    if (length <= 0 || length > 4 * 1024 * 1024) return null;
    var body = new byte[length];
    if (!await ReadExactAsync(input, body)) return null;
    return JsonNode.Parse(Encoding.UTF8.GetString(body)) as JsonObject;
}

static async Task<bool> ReadExactAsync(Stream input, byte[] buffer)
{
    int read = 0;
    while (read < buffer.Length)
    {
        int n = await input.ReadAsync(buffer.AsMemory(read));
        if (n == 0) return false;
        read += n;
    }
    return true;
}

static async Task WriteMessageAsync(Stream output, JsonObject message)
{
    var body = Encoding.UTF8.GetBytes(message.ToJsonString());
    var header = new byte[4];
    BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
    await output.WriteAsync(header);
    await output.WriteAsync(body);
    await output.FlushAsync();
}

// Uygulamayı tarayıcının iş nesnesinden (job object) ayrı başlatır; yoksa köprü kapanınca
// tarayıcı uygulamayı da kapatabilir. Tarayıcının kanal tanıtıcıları da devredilmez.
static void LaunchDetached(string exe)
{
    const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
    const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    var si = new Native.STARTUPINFO { cb = Marshal.SizeOf<Native.STARTUPINFO>() };
    var dir = Path.GetDirectoryName(exe);

    if (Native.CreateProcess(exe, null, IntPtr.Zero, IntPtr.Zero, false,
            CREATE_BREAKAWAY_FROM_JOB | CREATE_NEW_PROCESS_GROUP, IntPtr.Zero, dir, ref si, out var pi)
        || Native.CreateProcess(exe, null, IntPtr.Zero, IntPtr.Zero, false,
            CREATE_NEW_PROCESS_GROUP, IntPtr.Zero, dir, ref si, out pi))
    {
        Native.CloseHandle(pi.hProcess);
        Native.CloseHandle(pi.hThread);
    }
}

static class Native
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcess(string? lpApplicationName, string? lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll")]
    public static extern bool CloseHandle(IntPtr handle);
}

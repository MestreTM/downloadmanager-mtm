// Ponte entre a extensão do navegador e o MDM (Chrome Native Messaging).
// O navegador abre um processo por mensagem: lê uma, entrega ao programa, responde e encerra.
using System.Diagnostics;
using System.Text.Json;
using Mdm.Core;

using var stdin = Console.OpenStandardInput();
using var stdout = Console.OpenStandardOutput();

IpcReply reply;
try
{
    if (await Ipc.ReadFrameAsync(stdin) is not { } message) return;
    var type = JsonSerializer.Deserialize<IpcRequest>(message, Ipc.Json)?.Type;
    var answer = await Ipc.SendAsync(message, 300);
    // Abrir o programa durante uma atualização travaria os arquivos que o instalador está trocando.
    var updating = Mutex.TryOpenExisting("MDM.Setup.7B1C6E0A", out _);
    if (answer is null && type != "ping" && !updating)
    {
        // UseShellExecute: o programa não herda os canais do navegador e continua aberto depois desta ponte.
        Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "MDM.exe"), "--background") { UseShellExecute = true })?.Dispose();
        answer = await Ipc.SendAsync(message, 20_000);
    }
    if (answer is null) Lang.Use(JsonStore.Load<Settings>(AppPaths.Settings).Language);
    reply = answer ?? new IpcReply { Ok = type == "ping", Error = type == "ping" ? null : updating ? T("O MDM está sendo atualizado. Tente de novo em instantes.") : T("O MDM não respondeu") };
    reply.Running = answer is not null;
}
catch (Exception ex)
{
    Log.Write("Ponte do navegador: " + ex);
    reply = new IpcReply { Error = ex.Message };
}

reply.Config ??= JsonStore.Load<ExtensionConfig>(AppPaths.ExtensionConfig);
await Ipc.WriteFrameAsync(stdout, JsonSerializer.SerializeToUtf8Bytes(reply, Ipc.Json));

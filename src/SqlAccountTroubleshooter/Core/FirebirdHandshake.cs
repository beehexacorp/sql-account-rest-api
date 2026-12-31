using System.Buffers.Binary;
using System.Net.Sockets;

namespace SqlAccountTroubleshooter.Core;

/// <summary>
/// Credential-free Firebird wire handshake: sends op_connect with an empty user id and no database name,
/// then reads one opcode. Any accept or reject proves "Firebird answers"; it does not prove the database file opens.
/// </summary>
public static class FirebirdHandshake
{
    private static readonly System.Collections.Concurrent.ConcurrentQueue<DateTimeOffset> Attempts = new();

    /// <summary>Times of this process's handshakes (last 50), so firebird.log lines they cause can be ignored.</summary>
    public static IReadOnlyCollection<DateTimeOffset> RecentAttempts => Attempts.ToArray();

    private static readonly int[] AnswerOpcodes = { 3 /*op_accept*/, 4 /*op_reject*/, 9 /*op_response*/, 94 /*op_accept_data*/, 98 /*op_cond_accept*/ };

    public static byte[] BuildConnectPacket()
    {
        int[] words =
        {
            1,   // op_connect
            19,  // op_attach
            3,   // CONNECT_VERSION3
            1,   // arch_generic
            0,   // database file name: empty XDR string
            1,   // protocol count
            0,   // user identification: empty (no user name, no password)
            10, 1, 2, 5, 2, // PROTOCOL_VERSION10, arch_generic, ptype_rpc..ptype_lazy_send, weight
        };
        var packet = new byte[words.Length * 4];
        for (var i = 0; i < words.Length; i++) BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(i * 4), words[i]);
        return packet;
    }

    /// <summary>
    /// Sends op_disconnect, then drains what the server still sends (bounded: 64 KB / 1 s) before closing, so the
    /// socket closes with FIN rather than RST and the server does not log a 10054 error for our visit.
    /// </summary>
    private static async Task CloseCleanlyAsync(TcpClient client, NetworkStream stream)
    {
        try
        {
            var disconnect = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(disconnect, 6); // op_disconnect
            using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await stream.WriteAsync(disconnect, drainCts.Token);
            client.Client.Shutdown(SocketShutdown.Send);
            var buf = new byte[4096];
            var total = 0;
            int n;
            while (total < 65536 && (n = await stream.ReadAsync(buf, drainCts.Token)) > 0) total += n;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or SocketException) { }
    }

    /// <returns>Known true when an answer opcode arrives; known false on refusal, timeout or an unexpected answer.</returns>
    public static async Task<Fact<bool>> TryAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        Attempts.Enqueue(DateTimeOffset.Now);
        while (Attempts.Count > 50) Attempts.TryDequeue(out _);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, cts.Token);
            var stream = client.GetStream();
            await stream.WriteAsync(BuildConnectPacket(), cts.Token);
            var reply = new byte[4];
            var read = 0;
            while (read < 4)
            {
                var n = await stream.ReadAsync(reply.AsMemory(read), cts.Token);
                if (n == 0) return Fact<bool>.Of(false);
                read += n;
            }
            var answered = AnswerOpcodes.Contains(BinaryPrimitives.ReadInt32BigEndian(reply));
            await CloseCleanlyAsync(client, stream);
            return Fact<bool>.Of(answered);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Fact<bool>.Of(false); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.HostNotFound) { return Fact<bool>.Unknown("database host name could not be resolved"); }
        catch (SocketException) { return Fact<bool>.Of(false); }
        catch (IOException) { return Fact<bool>.Of(false); }
    }
}

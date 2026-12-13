using System.Net.Sockets;
using System.Text;

namespace Client;

class Program
{
    const int MAP_W = 20;
    const int MAP_H = 10;
    static bool _isRunning = true;

    static async Task Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.CursorVisible = false;

        Console.Write("닉네임을 입력하세요: ");
        string nick = Console.ReadLine()?.Trim() ?? "Player";
        if (string.IsNullOrEmpty(nick)) nick = "Player";

        Console.Write("방 코드를 입력하세요 (예: ROOM1): ");
        string roomCode = Console.ReadLine()?.Trim() ?? "ROOM1";
        if (string.IsNullOrEmpty(roomCode)) roomCode = "ROOM1";

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", 7777);
        var stream = client.GetStream();

        await SendPacketAsync(stream, 1, $"{nick}|{roomCode}");

        // 서버 패킷 수신 루프
        _ = Task.Run(async () =>
        {
            while (_isRunning && client.Connected)
            {
                var (type, body) = await ReadPacketAsync(stream);
                if (type == 0) break;

                if (type == 3) RenderState(body);
                else if (type == 6)
                {
                    Console.Clear();
                    Console.WriteLine("==========================================");
                    Console.WriteLine("             [ 매치 종료 결과 ]           ");
                    Console.WriteLine("==========================================");
                    Console.WriteLine(body);
                    Console.WriteLine("==========================================");
                    Console.WriteLine("아무 키나 누르면 종료합니다...");
                    _isRunning = false;
                }
            }
        });

        // 키보드 입력 루프
        while (_isRunning)
        {
            if (Console.KeyAvailable)
            {
                var key = Console.ReadKey(true).Key;
                if (key == ConsoleKey.W || key == ConsoleKey.UpArrow) await SendPacketAsync(stream, 2, "W");
                else if (key == ConsoleKey.S || key == ConsoleKey.DownArrow) await SendPacketAsync(stream, 2, "S");
                else if (key == ConsoleKey.A || key == ConsoleKey.LeftArrow) await SendPacketAsync(stream, 2, "A");
                else if (key == ConsoleKey.D || key == ConsoleKey.RightArrow) await SendPacketAsync(stream, 2, "D");
                else if (key == ConsoleKey.Spacebar) await SendPacketAsync(stream, 4, "USE");
            }
            await Task.Delay(20);
        }

        Console.ReadKey(true);
    }

    static void RenderState(string state)
    {
        var parts = state.Split('|');
        Console.SetCursorPosition(0, 0);

        if (parts[0] == "WAIT")
        {
            Console.WriteLine($"[방 코드: {parts[1]}] 상대 플레이어 접속 대기 중... ({parts[2]}/2)     ");
            return;
        }

        int sec = int.Parse(parts[1]);
        var coin = parts[2].Split(',').Select(int.Parse).ToArray();
        var item = parts[3].Split(',').Select(int.Parse).ToArray();
        var p1 = parts[4].Split(',');
        var p2 = parts[5].Split(',');

        int p1x = int.Parse(p1[1]), p1y = int.Parse(p1[2]);
        int p2x = int.Parse(p2[1]), p2y = int.Parse(p2[2]);

        Console.WriteLine($"=== BATTLE ARENA | 남은 시간: {sec,3}초 ===          ");
        Console.WriteLine($"[1] {p1[0]}: {p1[3]}점 (보너스아이템: {(p1[4] == "1" ? "보유" : "없음")})   ");
        Console.WriteLine($"[2] {p2[0]}: {p2[3]}점 (보너스아이템: {(p2[4] == "1" ? "보유" : "없음")})   ");
        Console.WriteLine(new string('-', MAP_W + 2));

        for (int y = 0; y < MAP_H; y++)
        {
            var sb = new StringBuilder("|");
            for (int x = 0; x < MAP_W; x++)
            {
                if (x == p1x && y == p1y) sb.Append('1');
                else if (x == p2x && y == p2y) sb.Append('2');
                else if (x == coin[0] && y == coin[1]) sb.Append('C');
                else if (x == item[0] && y == item[1]) sb.Append('I');
                else sb.Append('.');
            }
            sb.Append('|');
            Console.WriteLine(sb.ToString());
        }
        Console.WriteLine(new string('-', MAP_W + 2));
        Console.WriteLine("이동: WASD / 방향키 | 아이템 사용(7초 2배): Space (미사용 종료 시 +30점)");
    }

    static async Task SendPacketAsync(NetworkStream stream, byte type, string body)
    {
        try
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            ushort totalLen = (ushort)(3 + bodyBytes.Length);
            byte[] packet = new byte[totalLen];
            BitConverter.GetBytes(totalLen).CopyTo(packet, 0);
            packet[2] = type;
            bodyBytes.CopyTo(packet, 3);
            await stream.WriteAsync(packet);
        }
        catch { }
    }

    static async Task<(byte type, string body)> ReadPacketAsync(NetworkStream stream)
    {
        byte[] header = new byte[3];
        int read = 0;
        while (read < 3)
        {
            int n = await stream.ReadAsync(header.AsMemory(read, 3 - read));
            if (n == 0) return (0, "");
            read += n;
        }
        ushort totalLen = BitConverter.ToUInt16(header, 0);
        byte type = header[2];
        int bodyLen = totalLen - 3;
        byte[] bodyBytes = new byte[bodyLen];
        read = 0;
        while (read < bodyLen)
        {
            int n = await stream.ReadAsync(bodyBytes.AsMemory(read, bodyLen - read));
            if (n == 0) return (0, "");
            read += n;
        }
        return (type, Encoding.UTF8.GetString(bodyBytes));
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace GameServer;

class PlayerSession
{
    public string Nickname { get; set; } = "";
    public string RoomCode { get; set; } = "";
    public TcpClient Client { get; set; } = null!;
    public NetworkStream Stream { get; set; } = null!;
    public int X { get; set; }
    public int Y { get; set; }
    public int Score { get; set; }
    public bool HasBonusItem { get; set; }
    public DateTime DoubleScoreUntil { get; set; } = DateTime.MinValue;
    public DateTime LastMoveTime { get; set; } = DateTime.MinValue;
}

class GameRoom
{
    public string RoomCode { get; }
    public List<PlayerSession> Players { get; } = new();
    public int CoinX { get; set; } = 10;
    public int CoinY { get; set; } = 5;
    public int ItemX { get; set; } = -1;
    public int ItemY { get; set; } = -1;
    public int RemainingSeconds { get; set; } = 100;
    public bool IsStarted { get; set; }
    public bool IsEnded { get; set; }
    public List<string> EventLogs { get; } = new();
    public object SyncLock { get; } = new();

    public GameRoom(string code) => RoomCode = code;
}

class Program
{
    const int MAP_W = 20;
    const int MAP_H = 10;
    static readonly ConcurrentDictionary<string, GameRoom> Rooms = new();
    static readonly DbManager Db = new();
    static readonly Random Rng = new();

    static async Task Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        await Db.InitAsync();

        var listener = new TcpListener(IPAddress.Any, 7777);
        listener.Start();
        Console.WriteLine("[Server] 포트 7777에서 클라이언트 접속 대기 중...");

        _ = Task.Run(GameTickLoopAsync);

        while (true)
        {
            var tcpClient = await listener.AcceptTcpClientAsync();
            _ = Task.Run(() => HandleClientAsync(tcpClient));
        }
    }

    static async Task HandleClientAsync(TcpClient client)
    {
        PlayerSession? session = null;
        try
        {
            var stream = client.GetStream();
            while (client.Connected)
            {
                var (type, payload) = await ReadPacketAsync(stream);
                if (type == 0) break;

                if (type == 1) // REQ_LOGIN: "닉네임|방코드"
                {
                    var parts = payload.Split('|');
                    string nick = parts[0].Trim();
                    string code = parts.Length > 1 ? parts[1].Trim() : "ROOM1";

                    var room = Rooms.GetOrAdd(code, c => new GameRoom(c));
                    lock (room.SyncLock)
                    {
                        if (room.Players.Count >= 2 || room.IsEnded)
                        {
                            _ = SendPacketAsync(stream, 5, "방이 가득 찼거나 이미 종료되었습니다.");
                            break;
                        }

                        session = new PlayerSession
                        {
                            Nickname = nick,
                            RoomCode = code,
                            Client = client,
                            Stream = stream,
                            X = room.Players.Count == 0 ? 2 : MAP_W - 3,
                            Y = MAP_H / 2
                        };
                        room.Players.Add(session);
                        room.EventLogs.Add($"[{DateTime.Now:HH:mm:ss}] {nick} 입장");

                        if (room.Players.Count == 2)
                        {
                            room.IsStarted = true;
                            SpawnCoin(room);
                            SpawnItem(room);
                            room.EventLogs.Add($"[{DateTime.Now:HH:mm:ss}] 2명 접속 완료 - 100초 매치 시작!");
                        }
                    }
                    Console.WriteLine($"[접속] {nick} -> 방({code})");
                    await SendPacketAsync(stream, 1, $"OK|{nick}|{code}");
                }
                else if (type == 2 && session != null) // REQ_MOVE: "W/A/S/D"
                {
                    if (!Rooms.TryGetValue(session.RoomCode, out var room)) continue;
                    lock (room.SyncLock)
                    {
                        if (!room.IsStarted || room.IsEnded) continue;
                        // 서버 권위 이동 속도 제한 (치팅 방어)
                        if ((DateTime.UtcNow - session.LastMoveTime).TotalMilliseconds < 80) continue;
                        session.LastMoveTime = DateTime.UtcNow;

                        int nx = session.X, ny = session.Y;
                        switch (payload)
                        {
                            case "W": ny--; break;
                            case "S": ny++; break;
                            case "A": nx--; break;
                            case "D": nx++; break;
                        }

                        if (nx >= 0 && nx < MAP_W && ny >= 0 && ny < MAP_H)
                        {
                            session.X = nx;
                            session.Y = ny;
                            CheckPickups(room, session);
                        }
                    }
                }
                else if (type == 4 && session != null) // REQ_USE_ITEM
                {
                    if (!Rooms.TryGetValue(session.RoomCode, out var room)) continue;
                    lock (room.SyncLock)
                    {
                        if (!room.IsStarted || room.IsEnded || !session.HasBonusItem) continue;
                        session.HasBonusItem = false;
                        session.DoubleScoreUntil = DateTime.UtcNow.AddSeconds(7);
                        room.EventLogs.Add($"[{room.RemainingSeconds}s] {session.Nickname} 아이템 사용! (7초간 코인 점수 2배)");
                    }
                }
            }
        }
        catch { /* 연결 종료 */ }
        finally
        {
            if (session != null) Console.WriteLine($"[퇴장] {session.Nickname}");
            client.Close();
        }
    }

    static void CheckPickups(GameRoom room, PlayerSession p)
    {
        if (p.X == room.CoinX && p.Y == room.CoinY)
        {
            int gain = DateTime.UtcNow < p.DoubleScoreUntil ? 20 : 10;
            p.Score += gain;
            room.EventLogs.Add($"[{room.RemainingSeconds}s] {p.Nickname} 코인 획득 (+{gain}점)");
            SpawnCoin(room);
            if (room.ItemX == -1 && Rng.Next(100) < 35) SpawnItem(room);
        }

        if (p.X == room.ItemX && p.Y == room.ItemY && !p.HasBonusItem)
        {
            p.HasBonusItem = true;
            room.ItemX = -1;
            room.ItemY = -1;
            room.EventLogs.Add($"[{room.RemainingSeconds}s] {p.Nickname} 보너스 아이템(I) 획득!");
        }
    }

    static void SpawnCoin(GameRoom room)
    {
        room.CoinX = Rng.Next(1, MAP_W - 1);
        room.CoinY = Rng.Next(1, MAP_H - 1);
    }

    static void SpawnItem(GameRoom room)
    {
        room.ItemX = Rng.Next(1, MAP_W - 1);
        room.ItemY = Rng.Next(1, MAP_H - 1);
    }

    static async Task GameTickLoopAsync()
    {
        int tickCount = 0;
        while (true)
        {
            await Task.Delay(100); // 초당 10틱 (100ms)
            tickCount++;
            bool oneSecondPassed = (tickCount % 10 == 0);

            foreach (var room in Rooms.Values)
            {
                List<PlayerSession> targets;
                string? statePacket = null;
                bool shouldFinish = false;

                lock (room.SyncLock)
                {
                    if (room.IsEnded) continue;
                    targets = room.Players.ToList();

                    if (!room.IsStarted)
                    {
                        statePacket = $"WAIT|{room.RoomCode}|{targets.Count}";
                    }
                    else
                    {
                        if (oneSecondPassed) room.RemainingSeconds--;

                        if (room.RemainingSeconds <= 0)
                        {
                            room.IsEnded = true;
                            shouldFinish = true;
                        }
                        else
                        {
                            var p1 = targets[0];
                            var p2 = targets[1];
                            statePacket = $"PLAY|{room.RemainingSeconds}|{room.CoinX},{room.CoinY}|{room.ItemX},{room.ItemY}|" +
                                          $"{p1.Nickname},{p1.X},{p1.Y},{p1.Score},{(p1.HasBonusItem ? 1 : 0)}|" +
                                          $"{p2.Nickname},{p2.X},{p2.Y},{p2.Score},{(p2.HasBonusItem ? 1 : 0)}";
                        }
                    }
                }

                if (statePacket != null)
                {
                    foreach (var p in targets)
                        _ = SendPacketAsync(p.Stream, 3, statePacket);
                }

                if (shouldFinish)
                {
                    await FinishMatchAsync(room);
                }
            }
        }
    }

    static async Task FinishMatchAsync(GameRoom room)
    {
        PlayerSession p1, p2;
        lock (room.SyncLock)
        {
            p1 = room.Players[0];
            p2 = room.Players[1];

            // 미사용 아이템 보유 시 +30점 보너스 판정
            if (p1.HasBonusItem) { p1.Score += 30; room.EventLogs.Add($"{p1.Nickname} 미사용 아이템 보너스 +30점!"); }
            if (p2.HasBonusItem) { p2.Score += 30; room.EventLogs.Add($"{p2.Nickname} 미사용 아이템 보너스 +30점!"); }
        }

        string winner = p1.Score > p2.Score ? p1.Nickname : (p2.Score > p1.Score ? p2.Nickname : "DRAW");
        string matchId = $"{DateTime.Now:yyyyMMddHHmmss}_{room.RoomCode}";

        await Db.SaveMatchResultAsync(matchId, room.RoomCode, p1.Nickname, p1.Score, p2.Nickname, p2.Score, winner, room.EventLogs);
        string top5 = await Db.GetTop5RankingAsync();

        string resultPayload = $"{p1.Nickname}:{p1.Score} vs {p2.Nickname}:{p2.Score} | 승자: {winner} | TOP5: {top5}";
        foreach (var p in room.Players)
            _ = SendPacketAsync(p.Stream, 6, resultPayload);
    }

    // 길이 머리말 패킷 송신: [전체길이 2byte][타입 1byte][UTF8 바디]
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

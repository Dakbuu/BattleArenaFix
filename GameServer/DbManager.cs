using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using MySqlConnector;
using StackExchange.Redis;

namespace GameServer;

public class DbSettings
{
    public string MySql { get; set; } = "";
    public string Redis { get; set; } = "";
    public string Mongo { get; set; } = "";
}

public class DbManager
{
    private readonly DbSettings _settings;
    private ConnectionMultiplexer? _redis;
    private IDatabase? _redisDb;
    private IMongoCollection<BsonDocument>? _mongoLogs;

    public DbManager()
    {
        string json = File.ReadAllText("dbsettings.json");
        _settings = JsonSerializer.Deserialize<DbSettings>(json) ?? new DbSettings();
    }

    public async Task InitAsync()
    {
        // 1. Redis 연결
        _redis = await ConnectionMultiplexer.ConnectAsync(_settings.Redis);
        _redisDb = _redis.GetDatabase();

        // 2. MongoDB 연결
        var mongoClient = new MongoClient(_settings.Mongo);
        var mongoDb = mongoClient.GetDatabase("battle_arena");
        _mongoLogs = mongoDb.GetCollection<BsonDocument>("match_logs");

        // 3. MySQL 연결 테스트
        await using var conn = new MySqlConnection(_settings.MySql);
        await conn.OpenAsync();
        Console.WriteLine("[DB] MySQL, Redis, MongoDB 연결 성공!");
    }

    // 매치 종료 시 3개 DB에 일괄 저장
    public async Task SaveMatchResultAsync(
        string matchId, string roomCode,
        string p1Name, int p1Score,
        string p2Name, int p2Score,
        string winner, List<string> eventLogs)
    {
        try
        {
            // 1. MySQL: 매치 기록 및 유저 누적 전적 트랜잭션 저장
            await using var conn = new MySqlConnection(_settings.MySql);
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();

            var insertMatch = new MySqlCommand(@"
                INSERT INTO match_history (match_id, room_code, p1_nickname, p1_score, p2_nickname, p2_score, winner)
                VALUES (@mid, @rc, @p1, @s1, @p2, @s2, @win);", conn, tx);
            insertMatch.Parameters.AddWithValue("@mid", matchId);
            insertMatch.Parameters.AddWithValue("@rc", roomCode);
            insertMatch.Parameters.AddWithValue("@p1", p1Name);
            insertMatch.Parameters.AddWithValue("@s1", p1Score);
            insertMatch.Parameters.AddWithValue("@p2", p2Name);
            insertMatch.Parameters.AddWithValue("@s2", p2Score);
            insertMatch.Parameters.AddWithValue("@win", winner);
            await insertMatch.ExecuteNonQueryAsync();

            await UpsertUserAsync(conn, tx, p1Name, p1Score, winner == p1Name, winner != "DRAW" && winner != p1Name, winner == "DRAW");
            await UpsertUserAsync(conn, tx, p2Name, p2Score, winner == p2Name, winner != "DRAW" && winner != p2Name, winner == "DRAW");

            await tx.CommitAsync();

            // 2. Redis: 최고 점수 갱신 (Sorted Set)
            if (_redisDb != null)
            {
                await UpdateBestScoreAsync(_redisDb, p1Name, p1Score);
                await UpdateBestScoreAsync(_redisDb, p2Name, p2Score);
            }

            // 3. MongoDB: 상세 판 로그(이벤트 타임라인) 저장
            if (_mongoLogs != null)
            {
                var doc = new BsonDocument
                {
                    { "match_id", matchId },
                    { "room_code", roomCode },
                    { "p1", new BsonDocument { { "nickname", p1Name }, { "score", p1Score } } },
                    { "p2", new BsonDocument { { "nickname", p2Name }, { "score", p2Score } } },
                    { "winner", winner },
                    { "events", new BsonArray(eventLogs) },
                    { "created_at", DateTime.UtcNow }
                };
                await _mongoLogs.InsertOneAsync(doc);
            }

            Console.WriteLine($"[DB] 매치({matchId}) 결과 저장 완료!");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[DB 오류] {ex.Message}");
        }
    }

    private async Task UpsertUserAsync(MySqlConnection conn, MySqlTransaction tx, string name, int score, bool win, bool loss, bool draw)
    {
        var cmd = new MySqlCommand(@"
            INSERT INTO users (nickname, wins, losses, draws, best_score)
            VALUES (@name, @w, @l, @d, @score)
            ON DUPLICATE KEY UPDATE
                wins = wins + @w,
                losses = losses + @l,
                draws = draws + @d,
                best_score = GREATEST(best_score, @score);", conn, tx);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@w", win ? 1 : 0);
        cmd.Parameters.AddWithValue("@l", loss ? 1 : 0);
        cmd.Parameters.AddWithValue("@d", draw ? 1 : 0);
        cmd.Parameters.AddWithValue("@score", score);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task UpdateBestScoreAsync(IDatabase db, string nickname, int newScore)
    {
        const string key = "battle_arena:rank:best";
        var current = await db.SortedSetScoreAsync(key, nickname);
        if (!current.HasValue || newScore > current.Value)
        {
            await db.SortedSetAddAsync(key, nickname, newScore);
        }
    }

    public async Task<string> GetTop5RankingAsync()
    {
        if (_redisDb == null) return "랭킹 정보 없음";
        var entries = await _redisDb.SortedSetRangeByRankWithScoresAsync("battle_arena:rank:best", 0, 4, Order.Descending);
        if (entries.Length == 0) return "기록 없음";
        return string.Join(" | ", entries.Select((e, idx) => $"{idx + 1}위 {e.Element}({e.Score}점)"));
    }
}

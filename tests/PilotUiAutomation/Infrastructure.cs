using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace PilotUiAutomation;

public sealed class ScenarioReport
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Status { get; set; } = "RUNNING";
    public long DurationMs { get; set; }
    public List<AssertionResult> Assertions { get; } = new();
    public List<string> Evidence { get; } = new();
    public string? Error { get; set; }
    public Dictionary<string, object?> Data { get; } = new();
}

public sealed record AssertionResult(string Name, bool Passed, string? Detail = null);

public sealed class CheckScope
{
    private readonly ScenarioReport _report;
    public CheckScope(ScenarioReport report) => _report = report;

    public bool Check(bool condition, string name, string? detail = null)
    {
        _report.Assertions.Add(new AssertionResult(name, condition, detail));
        Console.WriteLine($"  [{(condition ? "PASS" : "FAIL")}] {name}{(detail is null ? "" : $" :: {detail}")}");
        return condition;
    }

    public void Require(bool condition, string name, string? detail = null)
    {
        if (!Check(condition, name, detail))
        {
            throw new InvalidOperationException($"Required assertion failed: {name}{(detail is null ? "" : $" ({detail})")}");
        }
    }
}

public sealed class StateAccessor
{
    private readonly JsonElement _root;
    public StateAccessor(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        _root = doc.RootElement.Clone();
    }

    public JsonElement Root => _root;

    public string Str(params string[] path)
    {
        var el = Navigate(path);
        return el.ValueKind == JsonValueKind.String ? el.GetString() ?? string.Empty : el.ToString();
    }

    public int Int(params string[] path)
    {
        var el = Navigate(path);
        return el.ValueKind == JsonValueKind.Number ? el.GetInt32() : int.Parse(el.GetString() ?? "0", CultureInfo.InvariantCulture);
    }

    public decimal Dec(params string[] path)
    {
        var el = Navigate(path);
        return el.ValueKind == JsonValueKind.Number ? el.GetDecimal() : decimal.Parse(el.GetString() ?? "0", CultureInfo.InvariantCulture);
    }

    public JsonElement Navigate(params string[] path)
    {
        var current = _root;
        foreach (var segment in path)
        {
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var next))
            {
                current = next;
            }
            else
            {
                throw new KeyNotFoundException($"state.json path not found: {string.Join('.', path)}");
            }
        }
        return current;
    }
}

public sealed class PilotContext : IDisposable
{
    public string RepoRoot { get; }
    public string ArtifactsDir { get; }
    public string WpfArtifactsDir { get; }
    public string StatePath { get; }
    public StateAccessor State { get; }
    public string ApiBase { get; }
    public string WpfProxyBase { get; } = "https://127.0.0.1:5100/";
    public string ProxyControlBase { get; } = "http://127.0.0.1:5101";
    public string DbConnectionString { get; }
    public HttpApi Api { get; }
    public Db Db { get; }
    public string AdminPassword { get; }
    public string CashierLogin { get; }
    public string CashierPassword { get; }
    public decimal Rate { get; }

    public PilotContext(string repoRoot)
    {
        RepoRoot = repoRoot;
        ArtifactsDir = Path.Combine(repoRoot, "artifacts", "pilot-e2e");
        WpfArtifactsDir = Path.Combine(ArtifactsDir, "wpf");
        Directory.CreateDirectory(WpfArtifactsDir);
        StatePath = Path.Combine(ArtifactsDir, "state.json");
        State = new StateAccessor(StatePath);
        ApiBase = State.Str("apiBase");
        AdminPassword = State.Str("adminLogin", "password");
        CashierLogin = State.Str("cashierLogin", "cedula");
        CashierPassword = State.Str("cashierLogin", "password");
        Rate = State.Dec("rate");

        var envConn = Environment.GetEnvironmentVariable("PILOT_DB_CONNECTION");
        if (string.IsNullOrWhiteSpace(envConn))
        {
            var password = Environment.GetEnvironmentVariable("PGPASSWORD")
                           ?? Environment.GetEnvironmentVariable("PILOT_DB_PASSWORD")
                           ?? ReadDotEnvValue(Path.Combine(repoRoot, ".env"), "DB_PASSWORD")
                           ?? string.Empty;
            envConn = $"Host=localhost;Port=5432;Database=commandcenter_pilot_e2e;Username=postgres;Password={password}";
        }
        DbConnectionString = envConn;
        Db = new Db(DbConnectionString);
        Api = new HttpApi(ApiBase);
        Api.Login("admin", AdminPassword);
    }

    private static string? ReadDotEnvValue(string path, string key)
    {
        if (!File.Exists(path)) return null;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith(key + "=", StringComparison.Ordinal))
            {
                return line[(key.Length + 1)..].Trim().Trim('"');
            }
        }
        return null;
    }

    public void Dispose() => Api.Dispose();
}

public sealed class Db
{
    private readonly string _connectionString;
    public Db(string connectionString) => _connectionString = connectionString;

    public object? Scalar(string sql, params (string Name, object? Value)[] parameters)
    {
        using var conn = new NpgsqlConnection(_connectionString);
        conn.Open();
        using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = cmd.ExecuteScalar();
        return result is DBNull ? null : result;
    }

    public decimal Decimal(string sql, params (string Name, object? Value)[] parameters)
    {
        var result = Scalar(sql, parameters);
        return result is null ? 0m : Convert.ToDecimal(result, CultureInfo.InvariantCulture);
    }

    public int Int(string sql, params (string Name, object? Value)[] parameters)
    {
        var result = Scalar(sql, parameters);
        return result is null ? 0 : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    public long Long(string sql, params (string Name, object? Value)[] parameters)
    {
        var result = Scalar(sql, parameters);
        return result is null ? 0L : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    public string String(string sql, params (string Name, object? Value)[] parameters)
        => Convert.ToString(Scalar(sql, parameters), CultureInfo.InvariantCulture) ?? string.Empty;

    public List<string[]> Rows(string sql, params (string Name, object? Value)[] parameters)
    {
        using var conn = new NpgsqlConnection(_connectionString);
        conn.Open();
        using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = cmd.ExecuteReader();
        var rows = new List<string[]>();
        while (reader.Read())
        {
            var values = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                values[i] = reader.IsDBNull(i) ? string.Empty : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? string.Empty;
            }
            rows.Add(values);
        }
        return rows;
    }

    public void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var conn = new NpgsqlConnection(_connectionString);
        conn.Open();
        using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }
}

public sealed class HttpApi : IDisposable
{
    private readonly HttpClient _client;
    private string? _token;

    public HttpApi(string baseAddress)
    {
        _client = new HttpClient { BaseAddress = new Uri(baseAddress.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(60) };
        _client.DefaultRequestHeaders.Add("X-Client-Version", "1.0.0");
        _client.DefaultRequestHeaders.Add("X-Client-Platform", "Desktop");
    }

    public string Login(string cedula, string password)
    {
        var (status, data, text) = PostJsonRaw("/api/auth/login", new { Cedula = cedula, Password = password }, token: null, allowStatuses: new[] { 200, 401, 403 });
        if (status == 403)
        {
            throw new InvalidOperationException("Login requires password change for " + cedula);
        }
        if (status != 200) throw new InvalidOperationException($"Login failed for {cedula}: HTTP {status} {text}");
        using var doc = JsonDocument.Parse(text);
        var token = doc.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null;
        _token = token ?? throw new InvalidOperationException("No token returned for " + cedula);
        return _token;
    }

    public (int Status, JsonElement Data, string Text) GetJson(string path)
        => SendJson(HttpMethod.Get, path, null, null, _token, new[] { 200 });

    public (int Status, JsonElement Data, string Text) PostJson(string path, object? body, string? idempotencyKey = null, int[]? allowStatuses = null)
        => SendJson(HttpMethod.Post, path, body, idempotencyKey, _token, allowStatuses ?? new[] { 200, 201, 204 });

    public (int Status, JsonElement Data, string Text) PutJson(string path, object body)
        => SendJson(HttpMethod.Put, path, body, null, _token, new[] { 200, 204 });

    public (int Status, byte[] Bytes, string ContentType) GetBytes(string path, int[]? allowStatuses = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path.TrimStart('/'));
        if (_token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var res = _client.Send(req);
        var bytes = res.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        var status = (int)res.StatusCode;
        if (!(allowStatuses ?? new[] { 200 }).Contains(status))
            throw new InvalidOperationException($"GET {path} -> HTTP {status}: {Encoding.UTF8.GetString(bytes).Substring(0, Math.Min(400, bytes.Length))}");
        return (status, bytes, res.Content.Headers.ContentType?.MediaType ?? string.Empty);
    }

    private (int Status, JsonElement Data, string Text) SendJson(HttpMethod method, string path, object? body, string? idempotencyKey, string? token, int[] allowed)
    {
        using var req = new HttpRequestMessage(method, path.TrimStart('/'));
        if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (idempotencyKey != null) req.Headers.Add("Idempotency-Key", idempotencyKey);
        if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var res = _client.Send(req);
        var text = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        var status = (int)res.StatusCode;
        JsonElement data = default;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                data = doc.RootElement.Clone();
            }
            catch
            {
                data = default;
            }
        }
        if (!allowed.Contains(status))
            throw new InvalidOperationException($"{method} {path} -> HTTP {status}: {text.Substring(0, Math.Min(600, text.Length))}");
        return (status, data, text);
    }

    private (int Status, JsonElement Data, string Text) PostJsonRaw(string path, object body, string? token, int[] allowStatuses)
        => SendJson(HttpMethod.Post, path, body, null, token, allowStatuses);

    public void Dispose() => _client.Dispose();
}

public static class JsonTools
{
    public static string? GetString(this JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : prop.Value.ToString();
            }
        }
        return null;
    }

    public static decimal GetDecimal(this JsonElement element, string name, decimal fallback = 0m)
    {
        if (element.ValueKind != JsonValueKind.Object) return fallback;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out var dec)) return dec;
                if (prop.Value.ValueKind == JsonValueKind.String && decimal.TryParse(prop.Value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)) return parsed;
            }
        }
        return fallback;
    }

    public static int GetInt(this JsonElement element, string name, int fallback = 0)
    {
        if (element.ValueKind != JsonValueKind.Object) return fallback;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var number)) return number;
                if (prop.Value.ValueKind == JsonValueKind.String && int.TryParse(prop.Value.GetString(), out var parsed)) return parsed;
            }
        }
        return fallback;
    }
}

using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace RunWise.Admin.Services;

public sealed record AdminUser(string Id, string Email);


public sealed record UserRow(
    string Id,
    string Email,
    DateTime CreatedAt,
    DateTime? LastSignInAt,
    bool EmailConfirmed,
    bool Disabled)
{
    public string? Username { get; init; }
    public int Runs { get; init; }
    public double TotalKm { get; init; }
    public DateTime? LastRunAt { get; init; }
}


public sealed record RunRow(string UserId, double DistanceKm, int DurationSeconds, DateTime StartedAt, bool HasHeartRate = false, string Id = "")
{
 
    public RunSource Source => Guid.TryParse(Id, out var g)
        ? g.Version switch { 3 => RunSource.WatchRun, 5 => RunSource.WatchWalk, _ => RunSource.RunWise }
        : RunSource.RunWise;


    public bool LooksWrong => DistanceKm > 100
        || (DurationSeconds > 0 && DistanceKm / (DurationSeconds / 3600.0) > 25 && DistanceKm > 0.5);
}

public enum RunSource { RunWise, WatchRun, WatchWalk }

public sealed record ProfileRow(string Id, bool HasBasics, int? Age, string? Gender, IReadOnlyList<string> Allergies, bool HasFoodsToAvoid);

public sealed record SchemaStatus(bool ProfileDietary, bool RunHeartRateSeries);


public sealed class SupabaseAdminClient(HttpClient http, SupabaseOptions options, ILogger<SupabaseAdminClient> log)
{
    private const int PageSize = 1000;  

    public async Task<(AdminUser? Admin, string? Error)> SignInAsync(string email, string password)
    {
        using var req = Request(HttpMethod.Post, "/auth/v1/token?grant_type=password", secret: false,
            new { email = email.Trim(), password });
        using var resp = await http.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
            return (null, "Wrong email or password.");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        if (!doc.RootElement.TryGetProperty("user", out var user) || Str(user, "id") is not string id)
            return (null, "Sign-in failed. Please try again.");

        var (isAdmin, checkError) = await IsAdminAsync(id);
        if (checkError != null)
            return (null, checkError);
        if (!isAdmin)
        {
            log.LogWarning("Non-admin sign-in attempt for user {UserId}", id);
            return (null, "This account isn't on the admin list. Run the insert from admins.sql with this email.");
        }
        return (new AdminUser(id, Str(user, "email") ?? email), null);
    }
    public async Task<(bool IsAdmin, string? Error)> IsAdminAsync(string userId)
    {
        if (!Guid.TryParse(userId, out _)) return (false, null);
        using var req = Request(HttpMethod.Get, $"/rest/v1/admins?select=user_id&user_id=eq.{userId}", secret: true);
        using var resp = await http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
        {
            log.LogError("Admin check failed: {Status} {Body}", resp.StatusCode, body);
            return (false, (int)resp.StatusCode switch
            {
                401 or 403 => "Supabase rejected the secret key. Set it again with dotnet user-secrets (it starts with sb_secret_).",
                404 => "The admins table wasn't found. Run admins.sql in the Supabase SQL Editor.",
                _ => $"Couldn't check admin access (Supabase {(int)resp.StatusCode}): {Short(body)}"
            });
        }
        using var doc = JsonDocument.Parse(body);
        return (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0, null);
    }

    private static string Short(string text) => text.Length <= 160 ? text : text[..160] + "…";

    // ---------- Users ----------

    public async Task<List<UserRow>> GetUsersAsync()
    {
        var accounts = await ListAuthUsersAsync();
        var usernames = await GetUsernamesAsync();
        var runsByUser = (await GetRunsAsync(since: null)).ToLookup(r => r.UserId);

        return accounts.Select(u =>
        {
            var runs = runsByUser[u.Id].ToList();
            return u with
            {
                Username = usernames.GetValueOrDefault(u.Id),
                Runs = runs.Count,
                TotalKm = runs.Sum(r => r.DistanceKm),
                LastRunAt = runs.Count > 0 ? runs.Max(r => r.StartedAt) : null
            };
        }).OrderByDescending(u => u.CreatedAt).ToList();
    }

    private async Task<List<UserRow>> ListAuthUsersAsync()
    {
        var users = new List<UserRow>();
        for (int page = 1; ; page++)
        {
            using var req = Request(HttpMethod.Get, $"/auth/v1/admin/users?page={page}&per_page=200", secret: true);
            using var resp = await http.SendAsync(req);
            await EnsureOk(resp, "list users");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (!doc.RootElement.TryGetProperty("users", out var list) || list.GetArrayLength() == 0) break;

            foreach (var u in list.EnumerateArray())
            {
                users.Add(new UserRow(
                    Str(u, "id") ?? "",
                    Str(u, "email") ?? "(no email)",
                    Date(u, "created_at") ?? DateTime.MinValue,
                    Date(u, "last_sign_in_at"),
                    Date(u, "email_confirmed_at") != null,
                    Date(u, "banned_until") > DateTime.UtcNow));
            }
            if (list.GetArrayLength() < 200) break;
        }
        return users;
    }

    private async Task<Dictionary<string, string>> GetUsernamesAsync()
    {
        var names = new Dictionary<string, string>();
        await foreach (var p in PagedAsync("/rest/v1/profiles?select=id,username&order=id"))
            if (Str(p, "id") is string id && Str(p, "username") is string name && name.Length > 0)
                names[id] = name;
        return names;
    }

    public async Task<string?> SetDisabledAsync(string userId, bool disabled)
    {
        if (!Guid.TryParse(userId, out _)) return "Unknown user.";
        using var req = Request(HttpMethod.Put, $"/auth/v1/admin/users/{userId}", secret: true,
            new { ban_duration = disabled ? "876000h" : "none" });  
        using var resp = await http.SendAsync(req);
        return resp.IsSuccessStatusCode ? null : $"Couldn't update the account ({(int)resp.StatusCode}).";
    }

    public async Task<string?> DeleteUserAsync(string userId)
    {
        if (!Guid.TryParse(userId, out _)) return "Unknown user.";
        using var req = Request(HttpMethod.Post, "/rest/v1/rpc/admin_delete_user", secret: true, new { p_user = userId });
        using var resp = await http.SendAsync(req);
        if (resp.IsSuccessStatusCode) return null;

        var body = await resp.Content.ReadAsStringAsync();
        log.LogError("Deleting user {User} failed: {Status} {Body}", userId, resp.StatusCode, body);
        if ((int)resp.StatusCode == 404 || body.Contains("PGRST202"))
            return "The delete function isn't set up yet. Run admin_delete_user.sql in the Supabase SQL Editor.";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (Str(doc.RootElement, "message") is string msg) return $"Couldn't delete the account: {msg}";
        }
        catch (JsonException) { }
        return $"Couldn't delete the account ({(int)resp.StatusCode}).";
    }

    public async Task<string?> SendPasswordResetAsync(string email)
    {
        using var req = Request(HttpMethod.Post, "/auth/v1/recover", secret: false, new { email });
        using var resp = await http.SendAsync(req);
        return resp.IsSuccessStatusCode ? null : $"Couldn't send the email ({(int)resp.StatusCode}).";
    }

    // ---------- Runs ----------

    public async Task<List<RunRow>> GetRunsAsync(DateTime? since, string? userId = null)
    {
        var filter = since is DateTime s ? $"&datecreated=gte.{Uri.EscapeDataString(s.ToUniversalTime().ToString("o"))}" : "";
        if (userId != null)
        {
            if (!Guid.TryParse(userId, out _)) return new();
            filter += $"&user_id=eq.{userId}";
        }

        var runs = new List<RunRow>();
        await foreach (var r in PagedAsync($"/rest/v1/runs?select=id,user_id,distance_km,duration_seconds,datecreated,avg_heart_rate{filter}&order=datecreated.desc"))
        {
            if (Str(r, "user_id") is not string owner || Date(r, "datecreated") is not DateTime started) continue;
            var hasHeartRate = r.TryGetProperty("avg_heart_rate", out var hr) && hr.ValueKind == JsonValueKind.Number;
            runs.Add(new RunRow(owner, Num(r, "distance_km"), (int)Num(r, "duration_seconds"), started, hasHeartRate, Str(r, "id") ?? ""));
        }
        return runs;
    }

    // ---------- Profiles (Insights) ----------
    public async Task<List<ProfileRow>> GetProfilesAsync(bool withDietary)
    {
        var columns = "id,weight_kg,height_cm,dateofbirth,gender" + (withDietary ? ",allergies,foods_to_avoid" : "");
        var today = DateTime.UtcNow.Date;
        var list = new List<ProfileRow>();
        await foreach (var p in PagedAsync($"/rest/v1/profiles?select={columns}&order=id"))
        {
            if (Str(p, "id") is not string id) continue;
            var dob = Date(p, "dateofbirth");
            int? age = null;
            if (dob is DateTime d && d.Year > 1900)
            {
                var a = today.Year - d.Year - (today < d.Date.AddYears(today.Year - d.Year) ? 1 : 0);
                if (a is >= 5 and <= 110) age = a;
            }
            var gender = Str(p, "gender");
            var hasBasics = Num(p, "weight_kg") > 0 && Num(p, "height_cm") > 0 && dob != null && !string.IsNullOrWhiteSpace(gender);

            var allergies = new List<string>();
            if (p.TryGetProperty("allergies", out var al) && al.ValueKind == JsonValueKind.Array)
                allergies.AddRange(al.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!));
            var avoid = !string.IsNullOrWhiteSpace(Str(p, "foods_to_avoid"));

            list.Add(new ProfileRow(id, hasBasics, age, gender?.Trim().ToLowerInvariant(), allergies, avoid));
        }
        return list;
    }

    public async Task<SchemaStatus> GetSchemaStatusAsync() =>
        new(await ColumnExistsAsync("profiles", "allergies"), await ColumnExistsAsync("runs", "heart_rate_series"));

    private async Task<bool> ColumnExistsAsync(string table, string column)
    {
        using var req = Request(HttpMethod.Get, $"/rest/v1/{table}?select={column}&limit=1", secret: true);
        using var resp = await http.SendAsync(req);
        return resp.IsSuccessStatusCode;   
    }

    public Task<int?> CountRunsWithHeartRateGraphAsync() =>
        CountAsync("/rest/v1/runs?select=id&heart_rate_series=not.is.null");


    private async Task<int?> CountAsync(string path)
    {
        using var req = Request(HttpMethod.Get, path + "&limit=1", secret: true);
        req.Headers.Add("Prefer", "count=exact");
        using var resp = await http.SendAsync(req);
        if (!resp.IsSuccessStatusCode) return null;
        var range = resp.Content.Headers.TryGetValues("Content-Range", out var values) ? values.FirstOrDefault()
                  : resp.Headers.TryGetValues("Content-Range", out var v2) ? v2.FirstOrDefault() : null;
        return range != null && int.TryParse(range[(range.IndexOf('/') + 1)..], out var total) ? total : null;
    }

    public async Task<(bool? HasBasics, bool? HasAllergies)> GetProfileStatusAsync(string userId, bool withDietary)
    {
        if (!Guid.TryParse(userId, out _)) return (null, null);
        var columns = "weight_kg,height_cm,dateofbirth,gender" + (withDietary ? ",allergies,foods_to_avoid" : "");
        await foreach (var p in PagedAsync($"/rest/v1/profiles?select={columns}&id=eq.{userId}"))
        {
            var basics = Num(p, "weight_kg") > 0 && Num(p, "height_cm") > 0 && Date(p, "dateofbirth") != null
                         && !string.IsNullOrWhiteSpace(Str(p, "gender"));
            bool? allergies = withDietary
                ? (p.TryGetProperty("allergies", out var al) && al.ValueKind == JsonValueKind.Array && al.GetArrayLength() > 0)
                  || !string.IsNullOrWhiteSpace(Str(p, "foods_to_avoid"))
                : null;
            return (basics, allergies);
        }
        return (false, withDietary ? false : null);
    }


    public async Task<UserRow?> GetUserAsync(string userId)
    {
        if (!Guid.TryParse(userId, out _)) return null;
        using var req = Request(HttpMethod.Get, $"/auth/v1/admin/users/{userId}", secret: true);
        using var resp = await http.SendAsync(req);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        await EnsureOk(resp, "get user");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var u = doc.RootElement;
        var row = new UserRow(
            Str(u, "id") ?? userId,
            Str(u, "email") ?? "(no email)",
            Date(u, "created_at") ?? DateTime.MinValue,
            Date(u, "last_sign_in_at"),
            Date(u, "email_confirmed_at") != null,
            Date(u, "banned_until") > DateTime.UtcNow);

        string? username = null;
        await foreach (var p in PagedAsync($"/rest/v1/profiles?select=username&id=eq.{userId}"))
            username = Str(p, "username");
        return row with { Username = string.IsNullOrEmpty(username) ? null : username };
    }

    private async IAsyncEnumerable<JsonElement> PagedAsync(string path)
    {
        for (int offset = 0; ; offset += PageSize)
        {
            using var req = Request(HttpMethod.Get, $"{path}&limit={PageSize}&offset={offset}", secret: true);
            using var resp = await http.SendAsync(req);
            await EnsureOk(resp, path.Split('?')[0]);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var count = 0;
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                count++;
                yield return row.Clone();
            }
            if (count < PageSize) yield break;
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path, bool secret, object? body = null)
    {
        var key = secret ? options.SecretKey : options.PublishableKey;
        var req = new HttpRequestMessage(method, options.Url.TrimEnd('/') + path);
        req.Headers.Add("apikey", key);
        if (secret && key.StartsWith("eyJ", StringComparison.Ordinal))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body != null) req.Content = JsonContent.Create(body);
        return req;
    }

    private async Task EnsureOk(HttpResponseMessage resp, string what)
    {
        if (resp.IsSuccessStatusCode) return;
        var body = await resp.Content.ReadAsStringAsync();
        log.LogError("Supabase {What} failed: {Status} {Body}", what, resp.StatusCode, body);
        throw new InvalidOperationException($"Supabase request failed ({what}, {(int)resp.StatusCode}).");
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double Num(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) ? 0
        : v.ValueKind == JsonValueKind.Number ? v.GetDouble()
        : v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d
        : 0;

    private static DateTime? Date(JsonElement e, string name) =>
        Str(e, name) is string s && DateTime.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}

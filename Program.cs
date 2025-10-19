using System.Text.Json;
using System.Text.Json.Nodes;
using FirebaseAdmin;
using FirebaseAdmin.Auth;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Firestore;


/*
cd path/to/AwqatSeeder
dotnet run -- --project your-project-id \
  --file ./hours.json \
  --credentials ./serviceAccount.json
*/
static int Usage()
{
    Console.Error.WriteLine("""
    Awqat Firestore Seeder (.NET)

    Usage:
      dotnet run -- --project <projectId> --file <hours.json> [--allowlist <emails.txt>] [--credentials <serviceAccount.json>] [--dry-run] [--create-missing-users]

    Options:
      --project                Firebase project ID (required)
      --file                   Path to hours JSON (required)
      --allowlist              Optional text file with emails (one per line) to allow-list
      --credentials            Optional path to service account JSON (otherwise uses GOOGLE_APPLICATION_CREDENTIALS or ADC)
      --dry-run                Print what would happen; do not write
      --create-missing-users   If an allowlist email has no Auth user, create one
    """);
    return 2;
}

string? GetArg(string name)
{
    var i = Array.IndexOf(args, name);
    if (i < 0) return null;
    if (i + 1 >= args.Length) return ""; // flag
    var next = args[i + 1];
    return next.StartsWith("--") ? "" : next;
}

bool HasFlag(string name) => Array.IndexOf(args, name) >= 0;

var projectId = GetArg("--project");
var filePath  = GetArg("--file");
var allowPath = GetArg("--allowlist");
var credPath  = GetArg("--credentials");
var dryRun    = HasFlag("--dry-run");
var createMissingUsers = HasFlag("--create-missing-users");

if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(filePath))
    Environment.Exit(Usage());

// ---------- Auth & Firestore init ----------
GoogleCredential credential;
if (!string.IsNullOrWhiteSpace(credPath))
{
    credential = GoogleCredential.FromFile(credPath);
}
else
{
    // Uses GOOGLE_APPLICATION_CREDENTIALS or gcloud ADC
    credential = GoogleCredential.GetApplicationDefault();
}

var app = FirebaseApp.Create(new AppOptions { Credential = credential });
var auth = FirebaseAuth.GetAuth(app);

var db = new FirestoreDbBuilder
{
    ProjectId = projectId,
    Credential = credential
}.Build();

// ---------- Constants & validators ----------
var DAY_IDS = new HashSet<string>(StringComparer.Ordinal)
{ "sat", "sun", "mon", "tue", "wed", "thu", "fri" };

var PLANETS = new HashSet<string>(StringComparer.Ordinal)
{ "saturn", "jupiter", "mars", "sun", "moon", "venus", "mercury" };

var RATINGS = new HashSet<string>(StringComparer.Ordinal)
{ "good", "very_good", "mixed", "bad", "very_bad" };

static (string en, string ur) ParseTextArray(JsonNode? node)
{
    string en = "", ur = "";
    if (node is JsonArray arr)
    {
        foreach (var item in arr)
        {
            if (item is JsonObject obj)
            {
                if (obj.TryGetPropertyValue("en", out var enNode) && enNode is JsonValue ev && ev.TryGetValue(out string? evs))
                    en = evs ?? en;
                if (obj.TryGetPropertyValue("ur", out var urNode) && urNode is JsonValue uv && uv.TryGetValue(out string? uvs))
                    ur = uvs ?? ur;
            }
        }
    }
    return (en, ur);
}

static void ValidateRow(JsonObject row, int i, HashSet<string> DAY_IDS, HashSet<string> PLANETS, HashSet<string> RATINGS)
{
    string Where() => $"row {i + 1}";
    if (!row.TryGetPropertyValue("day_id", out var dayNode) || dayNode is not JsonValue dv || !dv.TryGetValue(out string? day) || !DAY_IDS.Contains(day!))
        throw new Exception($"{Where()}: invalid day_id");
    if (!row.TryGetPropertyValue("hour", out var hourNode) || hourNode is not JsonValue hv || !hv.TryGetValue(out int hour) || hour < 1 || hour > 12)
        throw new Exception($"{Where()}: hour must be 1..12");
    if (!row.TryGetPropertyValue("is_day", out var isDayNode) || isDayNode is not JsonValue idv || !idv.TryGetValue(out int is_day) || (is_day != 0 && is_day != 1))
        throw new Exception($"{Where()}: is_day must be 0 or 1");
    if (row.TryGetPropertyValue("planet_id", out var pNode) && pNode is JsonValue pv && pv.TryGetValue(out string? planet) && planet != null && !PLANETS.Contains(planet))
        throw new Exception($"{Where()}: invalid planet_id");
    if (!row.TryGetPropertyValue("rating", out var rNode) || rNode is not JsonValue rv || !rv.TryGetValue(out string? rating) || !RATINGS.Contains(rating!))
        throw new Exception($"{Where()}: invalid rating");
}

// ---------- Load hours.json ----------
if (!File.Exists(filePath))
    throw new FileNotFoundException("hours.json not found", filePath);

JsonNode root;
try
{
    var json = await File.ReadAllTextAsync(filePath);
    root = JsonNode.Parse(json) ?? throw new Exception("Empty JSON");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Failed to parse {filePath}: {ex.Message}");
    return 1;
}

if (root is not JsonArray rows)
{
    Console.Error.WriteLine("Expected top-level JSON array");
    return 1;
}

// ---------- Upsert dayHours (1 document per day) ----------
var grouped = new Dictionary<string, (List<Dictionary<string, object?>> Day, List<Dictionary<string, object?>> Night)>(
    StringComparer.Ordinal);

foreach (var (node, idx) in rows.Select((n, i) => (n, i)))
{
    if (node is not JsonObject row) throw new Exception($"Row {idx + 1} is not an object");
    ValidateRow(row, idx, DAY_IDS, PLANETS, RATINGS);

    var dayId  = row["day_id"]!.GetValue<string>(); // "sat".."fri"
    var hour   = row["hour"]!.GetValue<int>();
    var isDay  = row["is_day"]!.GetValue<int>();    // 1=day, 0=night
    var planet = row["planet_id"]?.GetValue<string?>();
    var rating = row["rating"]!.GetValue<string>();
    var (en, ur) = ParseTextArray(row["text"]);

    var item = new Dictionary<string, object?>
    {
        ["hour"] = hour,
        ["planet_id"] = planet,
        ["rating"] = rating,
        ["text"] = new Dictionary<string, object?> { ["en"] = en, ["ur"] = ur }
    };

    if (!grouped.TryGetValue(dayId, out var tuple))
    {
        tuple = (new List<Dictionary<string, object?>>(), new List<Dictionary<string, object?>>());
        grouped[dayId] = tuple;
    }
    if (isDay == 1) tuple.Day.Add(item); else tuple.Night.Add(item);
}

// sort hours and write one doc per day
WriteBatch batch = db.StartBatch();
int docs = 0;

foreach (var kv in grouped)
{
    var dayId = kv.Key;
    var (dayList, nightList) = kv.Value;

    dayList.Sort((a, b) => ((int)a["hour"]!).CompareTo((int)b["hour"]!));
    nightList.Sort((a, b) => ((int)a["hour"]!).CompareTo((int)b["hour"]!));

    var docRef = db.Collection("dayHours").Document(dayId);
    var payload = new Dictionary<string, object?>
    {
        ["day"] = dayList,
        ["night"] = nightList
    };

    if (dryRun)
    {
        Console.WriteLine($"[DRY RUN] dayHours/{dayId} <= {JsonSerializer.Serialize(payload)}");
    }
    else
    {
        batch.Set(docRef, payload, SetOptions.MergeAll);
    }
    docs++;
}

if (!dryRun) await batch.CommitAsync();
Console.WriteLine($"dayHours: upserted {docs} document(s){(dryRun ? " (dry-run)" : "")}.");


Console.WriteLine("Done.");
return 0;

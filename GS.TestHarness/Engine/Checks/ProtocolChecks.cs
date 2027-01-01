/* Copyright(C) 2026  Rob Morgan (robert.morgan.e@gmail.com)

    This program is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published
    by the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace GS.TestHarness.Engine.Checks;

/// <summary>
/// The Alpaca HTTP protocol itself, below the interface: the management API, transaction IDs, the JSON reply's
/// shape, how errors and bad requests are answered, and discovery. Alpaca only.
/// </summary>
public sealed class ProtocolChecks : ICheckGroup
{
    /// <summary>
    /// A whole number from a reply, or null when it isn't one (a string, 4242.0, too big): a check then fails on the
    /// value instead of the group stopping on a FormatException.
    /// </summary>
    private static long? Int(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var v) ? v : null;

    /// <summary>A string from a reply, or null when it's another JSON type (GetString would throw).</summary>
    private static string? Str(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    public const string ApiReference = "https://ascom-standards.org/api/";

    public string Name => "Protocol";
    public string Description => "Alpaca only: management API, ClientTransactionID/ServerTransactionID, JSON reply shape, error numbers, HTTP 400 for bad requests, parameter casing and UDP discovery.";

    public string? SkipReason(CheckContext ctx)
        => ctx.Target.Kind != TargetKind.Alpaca ? "it's a COM driver, not an Alpaca server"
            : !ctx.Options.IncludeProtocol ? "protocol checks are turned off for this run" : null;

    private static readonly string[] ReplyFields = ["ClientTransactionID", "ServerTransactionID", "ErrorNumber", "ErrorMessage"];

    /// <summary>An HTTP client for the target's Alpaca server (with its credentials, if any).</summary>
    internal static HttpClient CreateHttp(CheckContext ctx)
    {
        var http = new HttpClient { BaseAddress = new Uri(ctx.Target.BaseUrl), Timeout = ctx.CallTimeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GS.TestHarness/1.0");
        if (!string.IsNullOrEmpty(ctx.Target.UserName))
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ctx.Target.UserName}:{ctx.Target.Password}")));
        return http;
    }

    /// <summary>The device's path on the Alpaca server.</summary>
    internal static string DevicePath(CheckContext ctx) => $"api/v1/telescope/{ctx.Target.DeviceNumber}";

    public async Task RunAsync(CheckContext ctx)
    {
        using var http = CreateHttp(ctx);
        var device = DevicePath(ctx);

        await ManagementAsync(ctx, http);
        await TransactionIdsAsync(ctx, http, device);
        await ReplyShapeAsync(ctx, http, device);
        await ErrorsAsync(ctx, http, device);
        await BadRequestsAsync(ctx, http, device);
        await MoreRequestsAsync(ctx, http, device);
        await DiscoveryAsync(ctx);
        await DiscoveryWideAsync(ctx);
    }

    internal sealed record Reply(HttpStatusCode Status, JsonElement? Json, string Body, double Ms, string? ContentType, Exception? Error)
    {
        public bool IsJson => Json is { ValueKind: JsonValueKind.Object };
        public JsonElement? Field(string name) => IsJson && Json!.Value.TryGetProperty(name, out var v) ? v : null;

        /// <summary>A field matched without regard to case, for telling a wrongly cased name from a missing one.</summary>
        public string? FieldNameIgnoringCase(string name)
            => IsJson ? Json!.Value.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Name : null;

        public string Shown => Error is not null ? $"{Error.GetType().Name}: {Error.Message}" : $"HTTP {(int)Status}: {Trim(Body)}";
        private static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s;
    }

    internal static async Task<Reply> SendAsync(CheckContext ctx, HttpClient http, HttpMethod method, string path,
        IEnumerable<KeyValuePair<string, string>>? form = null)
    {
        ctx.Token.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (form is not null) request.Content = new FormUrlEncodedContent(form);
            using var response = await http.SendAsync(request, ctx.Token);
            var body = await response.Content.ReadAsStringAsync(ctx.Token);
            JsonElement? json = null;
            try
            {
                using var document = JsonDocument.Parse(body);
                json = document.RootElement.Clone();
            }
            catch (JsonException) { }
            return new Reply(response.StatusCode, json, body, watch.Elapsed.TotalMilliseconds, response.Content.Headers.ContentType?.MediaType, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ctx.Token.IsCancellationRequested)
        {
            return new Reply(0, null, "", watch.Elapsed.TotalMilliseconds, null, ex);
        }
    }

    internal static Task<Reply> GetAsync(CheckContext ctx, HttpClient http, string path) => SendAsync(ctx, http, HttpMethod.Get, path);

    private static Task<Reply> PutAsync(CheckContext ctx, HttpClient http, string path, params (string Key, string Value)[] form)
        => SendAsync(ctx, http, HttpMethod.Put, path, form.Select(f => KeyValuePair.Create(f.Key, f.Value)));

    // ---------- Management API ----------

    private static async Task ManagementAsync(CheckContext ctx, HttpClient http)
    {
        var versions = await GetAsync(ctx, http, "management/apiversions?ClientID=1&ClientTransactionID=1");
        var hasV1 = versions.Field("Value") is { ValueKind: JsonValueKind.Array } arr && arr.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.Number && Int(v) == 1);
        ctx.Report("Management.ApiVersions", "/management/apiversions", hasV1 ? Outcome.Pass : Outcome.Fail,
            hasV1 ? "apiversions lists version 1." : "apiversions doesn't list version 1.",
            expected: "{\"Value\":[1], ...}", actual: versions.Shown, ms: versions.Ms, reference: ApiReference,
            fix: "GET /management/apiversions must return a JSON reply whose Value is an array of the supported API versions, [1].",
            sourcePatterns: ["apiversions"]);

        var description = await GetAsync(ctx, http, "management/v1/description?ClientID=1&ClientTransactionID=2");
        var value = description.Field("Value");
        var missing = new[] { "ServerName", "Manufacturer", "ManufacturerVersion", "Location" }
            .Where(f => value is not { ValueKind: JsonValueKind.Object } v || !v.TryGetProperty(f, out _)).ToList();
        ctx.Report("Management.Description", "/management/v1/description", missing.Count == 0 ? Outcome.Pass : Outcome.Fail,
            missing.Count == 0 ? "description has ServerName, Manufacturer, ManufacturerVersion and Location." : $"description is missing {string.Join(", ", missing)}.",
            actual: description.Shown, ms: description.Ms, reference: ApiReference,
            fix: "GET /management/v1/description must return Value = { ServerName, Manufacturer, ManufacturerVersion, Location }.",
            sourcePatterns: ["ManufacturerVersion", "management/v1/description"]);
        if (value is { ValueKind: JsonValueKind.Object } d)
        {
            string S(string n) => d.TryGetProperty(n, out var p) ? p.ToString() : "";
            ctx.Identity = ctx.Identity with { ServerDescription = $"{S("ServerName")} {S("ManufacturerVersion")} ({S("Manufacturer")})".Trim() };
        }

        var devices = await GetAsync(ctx, http, "management/v1/configureddevices?ClientID=1&ClientTransactionID=3");
        var list = devices.Field("Value") is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToList() : null;
        var ours = list?.FirstOrDefault(e => e.ValueKind == JsonValueKind.Object
                                             && e.TryGetProperty("DeviceType", out var t) && string.Equals(Str(t), "Telescope", StringComparison.OrdinalIgnoreCase)
                                             && e.TryGetProperty("DeviceNumber", out var n) && n.ValueKind == JsonValueKind.Number && Int(n) == ctx.Target.DeviceNumber);
        string? problem = list is null ? "Value isn't an array"
            : ours is not { ValueKind: JsonValueKind.Object } o ? $"telescope {ctx.Target.DeviceNumber} isn't listed"
            : new[] { "DeviceName", "DeviceType", "DeviceNumber", "UniqueID" }.FirstOrDefault(f => !o.TryGetProperty(f, out _)) is { } f ? $"its entry has no {f}"
            : o.GetProperty("UniqueID").ValueKind != JsonValueKind.String ? "its UniqueID isn't a string"
            : string.IsNullOrWhiteSpace(o.GetProperty("UniqueID").GetString()) ? "its UniqueID is empty" : null;
        ctx.Report("Management.ConfiguredDevices", "/management/v1/configureddevices", problem is null ? Outcome.Pass : Outcome.Fail,
            problem is null ? $"configureddevices lists telescope {ctx.Target.DeviceNumber}." : $"configureddevices: {problem}.",
            actual: devices.Shown, ms: devices.Ms, reference: ApiReference,
            fix: "GET /management/v1/configureddevices must list every device as { DeviceName, DeviceType, DeviceNumber, UniqueID }, " +
                 "with a UniqueID that never changes (a GUID), so clients can recognise the device.",
            sourcePatterns: ["configureddevices", "UniqueID"]);

        // The UniqueID must never change: compare with the last saved run of this device.
        if (ours is { ValueKind: JsonValueKind.Object } me && me.TryGetProperty("UniqueID", out var uid) && Str(uid) is { Length: > 0 } uniqueId)
        {
            ctx.Identity = ctx.Identity with { UniqueId = uniqueId };
            if (ctx.Previous?.Identity.UniqueId is { Length: > 0 } before)
                ctx.Report("Management.UniqueIdStable", "/management/v1/configureddevices",
                    string.Equals(before, uniqueId, StringComparison.OrdinalIgnoreCase) ? Outcome.Pass : Outcome.Fail,
                    string.Equals(before, uniqueId, StringComparison.OrdinalIgnoreCase)
                        ? $"UniqueID is the same as in the run of {ctx.Previous.Started:yyyy-MM-dd HH:mm}."
                        : $"UniqueID changed since the run of {ctx.Previous.Started:yyyy-MM-dd HH:mm}.",
                    expected: before, actual: uniqueId, reference: ApiReference,
                    fix: "A device's UniqueID must stay the same for ever (across restarts, reinstalls and upgrades): clients " +
                         "use it to recognise the device. Generate it once and save it in the settings.",
                    sourcePatterns: ["UniqueID", "UniqueId"]);
            else
                ctx.Report("Management.UniqueIdStable", "/management/v1/configureddevices", Outcome.Info,
                    "No earlier run of this device to compare the UniqueID with; the next run will.", actual: uniqueId);
        }
        if (list is not null)
        {
            // Compared as sent: a string's text, any other type's raw JSON (two different numeric IDs aren't a duplicate).
            var ids = list.Where(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("UniqueID", out _))
                .Select(e => e.GetProperty("UniqueID") is var u && Str(u) is { } text ? text : u.GetRawText()).ToList();
            if (ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count)
                ctx.Report("Management.UniqueIds", "/management/v1/configureddevices", Outcome.Fail, "Two devices share a UniqueID.",
                    actual: string.Join(", ", ids), reference: ApiReference,
                    fix: "Each device needs its own UniqueID.", sourcePatterns: ["UniqueID"]);
        }
    }

    // ---------- Transaction IDs ----------

    private static async Task TransactionIdsAsync(CheckContext ctx, HttpClient http, string device)
    {
        var first = await GetAsync(ctx, http, $"{device}/name?ClientID=7&ClientTransactionID=4242");
        if (!first.IsJson)
        {
            ctx.Report("Reply.Json", $"GET {device}/name", Outcome.Fail, "The reply isn't a JSON object.", actual: first.Shown,
                ms: first.Ms, reference: ApiReference, fix: "Every Alpaca device reply must be a JSON object.");
            return;
        }
        var echoed = first.Field("ClientTransactionID");
        ctx.Report("ClientTransactionID.Echo", "ClientTransactionID",
            echoed is { ValueKind: JsonValueKind.Number } e && Int(e) == 4242 ? Outcome.Pass : Outcome.Fail,
            "The reply's ClientTransactionID " + (echoed is { ValueKind: JsonValueKind.Number } e2 && Int(e2) == 4242 ? "matches the request's." : "doesn't match the request's."),
            expected: "4242", actual: echoed?.ToString() ?? "(missing)", ms: first.Ms, reference: ApiReference,
            fix: "Return the request's ClientTransactionID unchanged in every reply, so clients can match replies to requests.",
            sourcePatterns: ["ClientTransactionID"]);

        var second = await GetAsync(ctx, http, $"{device}/name?ClientID=7&ClientTransactionID=4243");
        var s1 = first.Field("ServerTransactionID");
        var s2 = second.Field("ServerTransactionID");
        var ok = s1 is { ValueKind: JsonValueKind.Number } a && s2 is { ValueKind: JsonValueKind.Number } b && Int(a) > 0 && Int(b) > Int(a);
        ctx.Report("ServerTransactionID.Increases", "ServerTransactionID", ok ? Outcome.Pass : Outcome.Fail,
            ok ? "ServerTransactionID is positive and increases." : "ServerTransactionID is missing, zero or doesn't increase.",
            expected: "a positive number that increases with each reply", actual: $"{s1?.ToString() ?? "(missing)"}, then {s2?.ToString() ?? "(missing)"}",
            reference: ApiReference, fix: "Give every reply a ServerTransactionID from a counter that starts at 1 and increases.",
            sourcePatterns: ["ServerTransactionID"]);

        // Query parameter names are case-insensitive.
        var lower = await GetAsync(ctx, http, $"{device}/name?clientid=7&clienttransactionid=4244");
        var lowerOk = lower.Status == HttpStatusCode.OK && lower.Field("ClientTransactionID") is { ValueKind: JsonValueKind.Number } l && Int(l) == 4244;
        ctx.Report("Query.CaseInsensitive", "query parameters", lowerOk ? Outcome.Pass : Outcome.Fail,
            lowerOk ? "Lower-case query parameter names (clienttransactionid) are accepted." : "Lower-case query parameter names aren't recognised.",
            expected: "ClientTransactionID 4244", actual: lower.Shown, reference: ApiReference,
            fix: "In GET requests, parameter names are case-insensitive: match ClientID and ClientTransactionID (and any " +
                 "other query parameter) ignoring case.", sourcePatterns: ["ClientTransactionID"]);

        // A missing or malformed ClientTransactionID is not an error.
        var none = await GetAsync(ctx, http, $"{device}/name");
        var noneOk = none.Status == HttpStatusCode.OK && none.Field("ClientTransactionID") is { ValueKind: JsonValueKind.Number } n && Int(n) == 0;
        ctx.Report("ClientTransactionID.Missing", "ClientTransactionID", noneOk ? Outcome.Pass : Outcome.Warning,
            noneOk ? "Without a ClientTransactionID the reply has 0." : "Without a ClientTransactionID the reply doesn't have 0.",
            expected: "HTTP 200 with ClientTransactionID 0", actual: none.Shown, reference: ApiReference,
            fix: "When the request has no ClientTransactionID, reply normally with ClientTransactionID 0.", sourcePatterns: ["ClientTransactionID"]);

        var bad = await GetAsync(ctx, http, $"{device}/name?ClientID=7&ClientTransactionID=abc");
        var badOk = bad.Status == HttpStatusCode.OK && bad.Field("ClientTransactionID") is { ValueKind: JsonValueKind.Number } z && Int(z) == 0;
        ctx.Report("ClientTransactionID.Invalid", "ClientTransactionID", badOk ? Outcome.Pass : Outcome.Warning,
            badOk ? "A non-numeric ClientTransactionID is answered with 0." : "A non-numeric ClientTransactionID isn't answered with 0.",
            expected: "HTTP 200 with ClientTransactionID 0", actual: bad.Shown, reference: ApiReference,
            fix: "A ClientTransactionID that isn't an unsigned 32-bit number should be treated as 0, not refused.",
            sourcePatterns: bad.Status == HttpStatusCode.BadRequest ? ["data validation error", "ClientTransactionID"] : ["ClientTransactionID"]);
    }

    // ---------- JSON reply shape ----------

    private static async Task ReplyShapeAsync(CheckContext ctx, HttpClient http, string device)
    {
        var reply = await GetAsync(ctx, http, $"{device}/rightascension?ClientID=7&ClientTransactionID=5");
        if (!reply.IsJson) return;
        var problems = new List<string>();
        foreach (var field in ReplyFields.Append("Value"))
        {
            if (reply.Field(field) is not null) continue;
            problems.Add(reply.FieldNameIgnoringCase(field) is { Length: > 0 } wrong ? $"{field} is spelled \"{wrong}\"" : $"{field} is missing");
        }
        if (reply.Field("ErrorNumber") is { ValueKind: JsonValueKind.Number } en && Int(en) == 0
            && reply.Field("ErrorMessage") is { } em && em.ToString().Length > 0)
            problems.Add("ErrorMessage isn't empty although ErrorNumber is 0");
        if (reply.Field("Value") is { } v && v.ValueKind != JsonValueKind.Number)
            problems.Add($"Value is a {v.ValueKind}, not a number");
        if (reply.ContentType is { } ct && !ct.Contains("json", StringComparison.OrdinalIgnoreCase))
            problems.Add($"Content-Type is {ct}");
        ctx.Report("Reply.Shape", "JSON reply", problems.Count == 0 ? Outcome.Pass : Outcome.Fail,
            problems.Count == 0 ? "The reply has Value, ClientTransactionID, ServerTransactionID, ErrorNumber and ErrorMessage, cased exactly." : "The reply's JSON isn't as Alpaca requires.",
            actual: problems.Count == 0 ? reply.Shown : string.Join("; ", problems), reference: ApiReference,
            fix: "Alpaca replies use exactly these (case-sensitive) names: Value, ClientTransactionID, ServerTransactionID, " +
                 "ErrorNumber, ErrorMessage, with Content-Type application/json and an empty ErrorMessage on success. " +
                 "Strict clients (ConformU, the ASCOM library with StrictCasing) reject other casings.",
            sourcePatterns: ["ErrorMessage"]);

        foreach (var (path, member) in new[] { ($"{device}/devicestate", "devicestate"), ($"{device}/connecting", "connecting") })
        {
            var r = await GetAsync(ctx, http, $"{path}?ClientID=7&ClientTransactionID=6");
            var ok = r.Status == HttpStatusCode.OK && r.Field("ErrorNumber") is { ValueKind: JsonValueKind.Number } n && Int(n) == 0;
            ctx.Report($"Endpoint.{member}", $"GET {member}", ok ? Outcome.Pass : Outcome.Fail,
                ok ? $"GET {member} answers." : $"GET {member} doesn't answer as ITelescopeV4 requires.",
                actual: r.Shown, reference: ApiReference,
                fix: $"Interface version 4 adds the {member} endpoint: implement GET /api/v1/telescope/{{n}}/{member}.",
                sourcePatterns: [member]);
        }
    }

    // ---------- Errors are replies with an ErrorNumber, not HTTP errors ----------

    private static async Task ErrorsAsync(CheckContext ctx, HttpClient http, string device)
    {
        var r = await GetAsync(ctx, http, $"{device}/canmoveaxis?Axis=9&ClientID=7&ClientTransactionID=7");
        var number = r.Field("ErrorNumber") is { ValueKind: JsonValueKind.Number } n ? (int?)Int(n) : null;
        var ok = r.Status == HttpStatusCode.OK && number == 0x401;
        ctx.Report("Errors.InvalidValue", "ErrorNumber", ok ? Outcome.Pass : Outcome.Fail,
            ok ? "An invalid value is answered with HTTP 200 and ErrorNumber 0x401." : "An invalid value isn't answered with HTTP 200 and ErrorNumber 0x401.",
            expected: "HTTP 200, ErrorNumber 1025 (0x401), a non-empty ErrorMessage", actual: r.Shown, reference: ApiReference,
            fix: r.Status != HttpStatusCode.OK
                ? "A device error (here, an invalid axis) is a normal reply: HTTP 200 with ErrorNumber and ErrorMessage set. " +
                  "HTTP 4xx is only for requests the server can't understand, and 5xx for server faults. Catch the driver's " +
                  "exception and turn it into ErrorNumber/ErrorMessage."
                : "Map InvalidValueException to ErrorNumber 0x401 (1025).",
            sourcePatterns: r.Status == HttpStatusCode.BadRequest ? ["data validation error", "InvalidModelStateResponseFactory"] : ["InvalidValueException", "ErrorNumber"]);
        if (ok && r.Field("ErrorMessage") is { } m && string.IsNullOrWhiteSpace(Str(m)))
            ctx.Report("Errors.Message", "ErrorMessage", Outcome.Warning, "An error reply has an empty ErrorMessage.",
                reference: ApiReference, fix: "Put a description of the error in ErrorMessage whenever ErrorNumber isn't 0.",
                sourcePatterns: ["ErrorMessage"]);
    }

    // ---------- Requests the server must refuse with HTTP 400 ----------

    private static async Task BadRequestsAsync(CheckContext ctx, HttpClient http, string device)
    {
        async Task Expect400(string id, string member, string what, Reply reply, string fix, Outcome otherwise = Outcome.Fail, params string[] patterns)
        {
            if (reply.Error is not null)
            {
                // No HTTP answer at all (a timeout or a dropped connection) is not a wrong status code.
                ctx.Report(id, member, Outcome.Error, $"{what}: the server gave no HTTP answer.",
                    expected: "HTTP 400 Bad Request", actual: reply.Shown, ms: reply.Ms, reference: ApiReference,
                    fix: "The server must answer a request it can't accept with HTTP 400; it must not hang or drop the connection.",
                    sourcePatterns: patterns);
                return;
            }
            var ok = reply.Status == HttpStatusCode.BadRequest;
            ctx.Report(id, member, ok ? Outcome.Pass : otherwise, ok ? $"{what}: HTTP 400, as required." : $"{what}: not refused with HTTP 400.",
                expected: "HTTP 400 Bad Request", actual: reply.Shown, ms: reply.Ms, reference: ApiReference, fix: fix, sourcePatterns: patterns);
        }

        await Expect400("BadRequest.DeviceNumber", "device number", "GET for telescope 99 (not configured)",
            await GetAsync(ctx, http, "api/v1/telescope/99/name?ClientID=7&ClientTransactionID=8"),
            "A request for a device number that isn't configured must get HTTP 400.", patterns: ["DeviceNumber"]);

        await Expect400("BadRequest.MissingParameter", "PUT parameters", "PUT targetrightascension without TargetRightAscension",
            await PutAsync(ctx, http, $"{device}/targetrightascension", ("ClientID", "7"), ("ClientTransactionID", "9")),
            "A PUT that lacks a required parameter must get HTTP 400 (with the problem in the body), before the driver is called.",
            patterns: ["TargetRightAscension", "BadRequest"]);

        await Expect400("BadRequest.BadNumber", "PUT parameters", "PUT TargetRightAscension=abc",
            await PutAsync(ctx, http, $"{device}/targetrightascension", ("TargetRightAscension", "abc"), ("ClientID", "7"), ("ClientTransactionID", "10")),
            "A parameter that can't be parsed (a number that isn't one) must get HTTP 400.", patterns: ["TargetRightAscension", "BadRequest"]);

        await Expect400("BadRequest.BadBoolean", "PUT parameters", "PUT Tracking=maybe",
            await PutAsync(ctx, http, $"{device}/tracking", ("Tracking", "maybe"), ("ClientID", "7"), ("ClientTransactionID", "11")),
            "A boolean parameter that isn't True or False must get HTTP 400.", patterns: ["Tracking", "BadRequest"]);

        // PUT body parameter names are case-sensitive in Alpaca; a wrongly cased name is a missing parameter.
        await Expect400("BadRequest.PutCasing", "PUT parameters", "PUT targetrightascension=12 (wrongly cased name)",
            await PutAsync(ctx, http, $"{device}/targetrightascension", ("targetrightascension", "12"), ("ClientID", "7"), ("ClientTransactionID", "12")),
            "PUT form parameter names are case-sensitive in the Alpaca API: a wrongly cased name should be treated as missing " +
            "(HTTP 400). Accepting it hides client bugs that other servers will reject.", Outcome.Warning, "BadRequest");

        var unknown = await GetAsync(ctx, http, $"{device}/nosuchmember?ClientID=7&ClientTransactionID=13");
        var unknownOk = unknown.Status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound;
        ctx.Report("BadRequest.UnknownMember", "unknown member", unknownOk ? Outcome.Pass : Outcome.Warning,
            unknownOk ? $"An unknown member gets HTTP {(int)unknown.Status}." : "An unknown member isn't refused with HTTP 400 or 404.",
            expected: "HTTP 400 (or 404)", actual: unknown.Shown, reference: ApiReference,
            fix: "A request for a member the device type doesn't have should get HTTP 400.");
    }

    // ---------- Discovery ----------

    // ---------- UTCDate format, locale, setup pages, HTTP methods ----------

    private static async Task MoreRequestsAsync(CheckContext ctx, HttpClient http, string device)
    {
        // UTCDate in JSON: "ISO 8601 format with 'Z' suffix to indicate UTC time".
        var utc = await GetAsync(ctx, http, $"{device}/utcdate?ClientID=7&ClientTransactionID=20");
        if (utc.Field("Value") is { ValueKind: JsonValueKind.String } v && v.GetString() is { } text)
        {
            var iso = text.EndsWith('Z') && DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed) && parsed.Kind == DateTimeKind.Utc;
            ctx.Report("UTCDate.Format", "UTCDate", iso ? Outcome.Pass : Outcome.Fail,
                iso ? $"UTCDate is sent as ISO 8601 UTC (\"{text}\")." : $"UTCDate is sent as \"{text}\", not ISO 8601 with a Z.",
                expected: "e.g. \"2026-11-14T20:15:30.1234567Z\"", actual: text, reference: CheckContext.DocsBase + "UTCDate",
                fix: "Over Alpaca, \"the DateTime value must be in ISO 8601 format with 'Z' suffix to indicate UTC time\": format it " +
                     "with DateTime.UtcNow.ToString(\"o\") (a DateTime of Kind Utc), not local time or a culture format.",
                sourcePatterns: ["UTCDate"]);
        }

        // Numbers are invariant culture: a decimal comma is not a number.
        var comma = await PutAsync(ctx, http, $"{device}/targetrightascension", ("TargetRightAscension", "12,5"), ("ClientID", "7"), ("ClientTransactionID", "21"));
        var commaOk = comma.Status == HttpStatusCode.BadRequest
                      || comma.Field("ErrorNumber") is { ValueKind: JsonValueKind.Number } en && Int(en) == 0x401;
        ctx.Report("BadRequest.DecimalComma", "PUT parameters", commaOk ? Outcome.Pass : Outcome.Fail,
            commaOk ? "\"12,5\" (a decimal comma) is refused." : "\"12,5\" (a decimal comma) was accepted as a number.",
            expected: "HTTP 400 (or ErrorNumber 0x401)", actual: comma.Shown, reference: ApiReference,
            fix: "Alpaca numbers always use a decimal point. Parse with CultureInfo.InvariantCulture: parsing with the PC's culture " +
                 "makes \"12,5\" 125 (or 12.5) on some systems and \"12.5\" fail on others (German, French...).",
            sourcePatterns: ["CultureInfo", "double.Parse", "Convert.ToDouble"]);

        // Setup pages.
        foreach (var (path, id) in new[] { ("setup", "Setup.Server"), ($"setup/v1/telescope/{ctx.Target.DeviceNumber}/setup", "Setup.Device") })
        {
            var r = await GetAsync(ctx, http, path);
            var html = r.Status == HttpStatusCode.OK && (r.ContentType?.Contains("html", StringComparison.OrdinalIgnoreCase) ?? false);
            ctx.Report(id, $"GET /{path}", html ? Outcome.Pass : Outcome.Warning,
                html ? $"GET /{path} returns an HTML page." : $"GET /{path} doesn't return an HTML page.",
                expected: "HTTP 200, text/html", actual: r.Error is null ? $"HTTP {(int)r.Status} {r.ContentType}" : r.Shown, reference: ApiReference,
                fix: "Alpaca servers provide HTML setup pages: /setup for the server and /setup/v1/{type}/{n}/setup for each " +
                     "device, so a user can configure it from a browser.",
                sourcePatterns: ["/setup", "setup/v1"]);
        }

        // Methods other than GET/PUT.
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Delete })
        {
            var r = await SendAsync(ctx, http, method, $"{device}/name?ClientID=7&ClientTransactionID=22");
            if (r.Error is not null)
            {
                ctx.Report($"BadRequest.Method{method.Method}", $"{method.Method} request", Outcome.Error,
                    $"{method.Method} to a device member got no HTTP answer.",
                    expected: "HTTP 405 (or 400/404)", actual: r.Shown, reference: ApiReference,
                    fix: "A request with the wrong HTTP method must be refused with 405 Method Not Allowed; it must not hang or drop the connection.");
                continue;
            }
            var ok = r.Status is HttpStatusCode.MethodNotAllowed or HttpStatusCode.BadRequest or HttpStatusCode.NotFound;
            ctx.Report($"BadRequest.Method{method.Method}", $"{method.Method} request", ok ? Outcome.Pass : (int)r.Status >= 500 ? Outcome.Fail : Outcome.Warning,
                ok ? $"{method.Method} to a device member is refused (HTTP {(int)r.Status})." : $"{method.Method} to a device member got HTTP {(int)r.Status}.",
                expected: "HTTP 405 (or 400/404)", actual: r.Shown, reference: ApiReference,
                fix: (int)r.Status >= 500 ? "A request with the wrong HTTP method crashed the server (HTTP 5xx): route only GET and PUT to device members."
                    : "Device members are GET (read) or PUT (write); anything else should be refused with 405 Method Not Allowed.");
        }
    }

    /// <summary>Discovery by each IPv4 subnet broadcast and IPv6 multicast interface, as clients on the network send it.</summary>
    private static async Task DiscoveryWideAsync(CheckContext ctx)
    {
        const int discoveryPort = 32227;
        var request = Encoding.ASCII.GetBytes("alpacadiscovery1");
        var networkIssues = new List<string>();

        async Task<List<string>> CollectAsync(UdpClient udp, string label)
        {
            var replies = new List<string>();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                while (true)
                {
                    var result = await udp.ReceiveAsync(timeout.Token);
                    replies.Add(Encoding.UTF8.GetString(result.Buffer));
                }
            }
            catch (OperationCanceledException) when (!ctx.Token.IsCancellationRequested) { }
            catch (SocketException ex) { networkIssues.Add($"{label} receive failed: {ex.Message}"); }
            return replies;
        }

        async Task<List<string>> AskIPv4Async(IReadOnlyList<IPAddress> broadcasts)
        {
            try
            {
                using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
                foreach (var broadcast in broadcasts)
                {
                    try
                    {
                        await udp.SendAsync(request, new IPEndPoint(broadcast, discoveryPort), ctx.Token);
                    }
                    catch (SocketException ex)
                    {
                        networkIssues.Add($"IPv4 broadcast to {broadcast} failed: {ex.Message}");
                    }
                }
                return await CollectAsync(udp, "IPv4 discovery");
            }
            catch (SocketException ex)
            {
                networkIssues.Add($"IPv4 discovery socket failed: {ex.Message}");
                return [];
            }
        }

        async Task<List<string>> AskIPv6Async(IReadOnlyList<DiscoveryInterface> interfaces)
        {
            if (interfaces.Count == 0) return [];
            try
            {
                using var udp = new UdpClient(AddressFamily.InterNetworkV6);
                udp.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
                foreach (var networkInterface in interfaces)
                {
                    try
                    {
                        udp.Client.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, networkInterface.Index);
                        var group = ScopedIPv6MulticastAddress(IPAddress.Parse("ff12::a1:9aca"), networkInterface.Index);
                        await udp.SendAsync(request, new IPEndPoint(group, discoveryPort), ctx.Token);
                    }
                    catch (SocketException ex)
                    {
                        networkIssues.Add($"IPv6 multicast on {networkInterface.Name} failed: {ex.Message}");
                    }
                }
                return await CollectAsync(udp, "IPv6 discovery");
            }
            catch (SocketException ex)
            {
                networkIssues.Add($"IPv6 discovery socket failed: {ex.Message}");
                return [];
            }
        }

        // The port as a number read from the JSON: a text match would take port 80 for 8080, and miss other spacing.
        bool Ours(string reply)
        {
            try
            {
                using var document = JsonDocument.Parse(reply);
                return document.RootElement.ValueKind == JsonValueKind.Object
                       && document.RootElement.TryGetProperty("AlpacaPort", out var advertised)
                       && advertised.ValueKind == JsonValueKind.Number
                       && advertised.TryGetInt32(out var port) && port == ctx.Target.Port;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        var v4Broadcasts = IPv4BroadcastAddresses(networkIssues);
        var v4 = await AskIPv4Async(v4Broadcasts);
        var v4Found = v4.Any(Ours);
        ctx.Report("Discovery.Broadcast", "UDP discovery", v4Found ? Outcome.Pass : Outcome.Warning,
            v4Found ? $"Broadcast discovery found this server ({v4.Count} repl{(v4.Count == 1 ? "y" : "ies")} in all)."
                : v4.Count == 0 ? $"No replies to IPv4 discovery broadcasts on UDP {discoveryPort}; expected AlpacaPort {ctx.Target.Port}."
                : $"IPv4 discovery got {v4.Count} replies, none advertising AlpacaPort {ctx.Target.Port}.",
            actual: $"Broadcasts: {string.Join(", ", v4Broadcasts)}. Replies: {string.Join(" ", v4.Take(5))}" + FormatNetworkIssues(networkIssues),
            reference: ApiReference,
            fix: "Clients find servers by broadcasting \"alpacadiscovery1\" to UDP 32227: listen on all addresses (not just " +
                 "localhost) and let UDP 32227 through the firewall.",
            sourcePatterns: ["alpacadiscovery", "32227"]);

        networkIssues.Clear();
        var v6Interfaces = IPv6MulticastInterfaces(networkIssues);
        var v6 = await AskIPv6Async(v6Interfaces);
        var v6Found = v6.Any(Ours);
        ctx.Report("Discovery.IPv6", "UDP discovery", v6Found ? Outcome.Pass : Outcome.Info,
            v6Found ? "IPv6 discovery (multicast ff12::a1:9aca) found this server."
                : v6Interfaces.Count == 0 ? "No multicast-capable IPv6 interfaces were available to probe."
                : "No answer to IPv6 discovery (multicast ff12::a1:9aca).",
            actual: $"Interfaces: {string.Join(", ", v6Interfaces.Select(i => $"{i.Name} (index {i.Index})"))}. Replies: {string.Join(" ", v6.Take(5))}" + FormatNetworkIssues(networkIssues),
            reference: ApiReference);
    }

    private sealed record DiscoveryInterface(string Name, int Index);

    private static List<IPAddress> IPv4BroadcastAddresses(List<string> issues)
    {
        var broadcasts = new HashSet<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || !nic.Supports(NetworkInterfaceComponent.IPv4)) continue;
                try
                {
                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null ||
                            unicast.IPv4Mask.Equals(IPAddress.Parse("255.255.255.255"))) continue;
                        broadcasts.Add(DirectedBroadcastAddress(unicast.Address, unicast.IPv4Mask));
                    }
                }
                catch (NetworkInformationException ex)
                {
                    issues.Add($"Couldn't inspect IPv4 addresses on {nic.Name}: {ex.Message}");
                }
            }
        }
        catch (NetworkInformationException ex)
        {
            issues.Add($"Couldn't enumerate IPv4 interfaces: {ex.Message}");
        }

        broadcasts.Add(IPAddress.Broadcast);
        return [.. broadcasts];
    }

    private static List<DiscoveryInterface> IPv6MulticastInterfaces(List<string> issues)
    {
        var interfaces = new List<DiscoveryInterface>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || !nic.Supports(NetworkInterfaceComponent.IPv6) || !nic.SupportsMulticast) continue;
                try
                {
                    var properties = nic.GetIPProperties();
                    var ipv6 = properties.GetIPv6Properties();
                    if (ipv6 is null || ipv6.Index <= 0 || !properties.UnicastAddresses.Any(u => u.Address.AddressFamily == AddressFamily.InterNetworkV6)) continue;
                    interfaces.Add(new DiscoveryInterface(nic.Name, ipv6.Index));
                }
                catch (NetworkInformationException ex)
                {
                    issues.Add($"Couldn't inspect IPv6 interface {nic.Name}: {ex.Message}");
                }
            }
        }
        catch (NetworkInformationException ex)
        {
            issues.Add($"Couldn't enumerate IPv6 interfaces: {ex.Message}");
        }
        return [.. interfaces.DistinctBy(i => i.Index)];
    }

    internal static IPAddress DirectedBroadcastAddress(IPAddress address, IPAddress mask)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(mask);
        if (address.AddressFamily != AddressFamily.InterNetwork || mask.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("An IPv4 address and mask are required.");
        var addressBytes = address.GetAddressBytes();
        var maskBytes = mask.GetAddressBytes();
        var broadcastBytes = new byte[addressBytes.Length];
        for (var i = 0; i < broadcastBytes.Length; i++) broadcastBytes[i] = (byte)(addressBytes[i] | ~maskBytes[i]);
        return new IPAddress(broadcastBytes);
    }

    internal static IPAddress ScopedIPv6MulticastAddress(IPAddress group, long interfaceIndex)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (!group.IsIPv6Multicast) throw new ArgumentException("An IPv6 multicast group is required.", nameof(group));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(interfaceIndex);
        return new IPAddress(group.GetAddressBytes(), interfaceIndex);
    }

    private static string FormatNetworkIssues(IReadOnlyList<string> issues)
        => issues.Count == 0 ? string.Empty : $" Network issues: {string.Join("; ", issues)}";

    private static async Task DiscoveryAsync(CheckContext ctx)
    {
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(ctx.Target.Host, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(ctx.Target.Host, ctx.Token);
        }
        catch (SocketException ex)
        {
            ctx.Report("Discovery", "UDP discovery", Outcome.Error, $"Couldn't resolve {ctx.Target.Host}: {ex.Message}");
            return;
        }
        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
        if (address is null) return;
        if (address.Equals(IPAddress.IPv6Loopback)) address = IPAddress.Loopback;

        using var udp = new UdpClient(address.AddressFamily);
        var request = Encoding.ASCII.GetBytes("alpacadiscovery1");
        string? reply = null;
        var watch = Stopwatch.StartNew();
        try
        {
            await udp.SendAsync(request, new IPEndPoint(address, 32227), ctx.Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var result = await udp.ReceiveAsync(timeout.Token);
            reply = Encoding.UTF8.GetString(result.Buffer);
        }
        catch (OperationCanceledException) when (!ctx.Token.IsCancellationRequested) { }
        catch (SocketException) { }

        if (reply is null)
        {
            ctx.Report("Discovery", "UDP discovery", Outcome.Warning, $"No answer to an Alpaca discovery request sent to {address}:32227.",
                expected: "{\"AlpacaPort\": " + ctx.Target.Port + "}", actual: "no reply in 3 s", reference: ApiReference,
                fix: "Alpaca servers should answer \"alpacadiscovery1\" on UDP port 32227 with {\"AlpacaPort\": <port>}, so " +
                     "clients can find them. Check that discovery is enabled and the firewall lets UDP 32227 in.",
                sourcePatterns: ["alpacadiscovery", "32227"]);
            return;
        }
        int? port = null;
        try
        {
            using var doc = JsonDocument.Parse(reply);
            if (doc.RootElement.TryGetProperty("AlpacaPort", out var p) && p.ValueKind == JsonValueKind.Number) port = Int(p) is { } ap and >= 0 and <= 65535 ? (int)ap : null;
        }
        catch (JsonException) { }
        ctx.Report("Discovery", "UDP discovery", port == ctx.Target.Port ? Outcome.Pass : port is null ? Outcome.Fail : Outcome.Warning,
            port == ctx.Target.Port ? $"Discovery answered with AlpacaPort {port} in {watch.ElapsedMilliseconds} ms."
                : port is null ? "The discovery reply isn't {\"AlpacaPort\": n}." : $"Discovery answered with port {port}, not {ctx.Target.Port}.",
            expected: "{\"AlpacaPort\": " + ctx.Target.Port + "}", actual: reply, reference: ApiReference,
            fix: port is null ? "Reply to discovery with exactly {\"AlpacaPort\": <port>} (the name is case-sensitive)."
                : "Another Alpaca server on this computer may have answered, or the server reports the wrong port.",
            sourcePatterns: ["AlpacaPort", "alpacadiscovery"]);
    }
}

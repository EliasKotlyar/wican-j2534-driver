// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WicanJ2534Configurator;

internal static class DevicePrepare
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    public static async Task<string> EnableBluetoothAsync(string host, CancellationToken token)
    {
        string trimmed = J2534Registry.RequireHost(host);
        using var http = new HttpClient { Timeout = RequestTimeout };
        string root = "http://" + trimmed;

        try
        {
            await PutSettingAsync(http, root + "/api/settings/j2534_server", obj =>
            {
                obj["enabled"] = JsonValue.Create(true);
            }, token).ConfigureAwait(false);

            await PutSettingAsync(http, root + "/api/settings/ble_manager", obj =>
            {
                obj["enabled"] = JsonValue.Create(true);
                obj["security_request"] = JsonValue.Create(false);
            }, token).ConfigureAwait(false);

            (int code, string body) submit = await SendAsync(
                http, HttpMethod.Post, root + "/api/settings/submit", null, token).ConfigureAwait(false);
            if (submit.code is < 200 or > 299)
                throw Fail("POST", root + "/api/settings/submit", submit.code, submit.body);

            if (!SubmittedReboot(submit.body, out bool reboot))
            {
                throw new InvalidOperationException(
                    "POST " + root + "/api/settings/submit returned HTTP " + submit.code
                    + " but the body did not say whether the device will reboot."
                    + Environment.NewLine + Clip(submit.body));
            }

            if (!reboot)
            {
                return "The WiCAN accepted the settings and did not reboot (they were already stored). "
                    + "Scan and pair. FFF5 and FFF6 appear only while Bluetooth is up.";
            }

            return "The WiCAN is rebooting. FFF5 and FFF6 appear only after that reboot. Then scan and pair.";
        }
        catch (TaskCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("The request timed out after 5 seconds.");
        }
    }

    private static async Task PutSettingAsync(HttpClient http, string url, Action<JsonObject> edit, CancellationToken token)
    {
        (int code, string body) got = await SendAsync(http, HttpMethod.Get, url, null, token).ConfigureAwait(false);
        if (got.code is < 200 or > 299)
            throw Fail("GET", url, got.code, got.body);

        JsonObject obj;
        try
        {
            if (JsonNode.Parse(got.body) is not JsonObject parsed)
            {
                throw new InvalidOperationException(
                    $"GET {url} returned HTTP {got.code} but the body is not a JSON object."
                    + Environment.NewLine + Clip(got.body));
            }

            obj = parsed;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"GET {url} returned HTTP {got.code} but the body is not JSON."
                + Environment.NewLine + Clip(got.body), ex);
        }

        DropInjected(obj);
        edit(obj);

        string payload = obj.ToJsonString();
        (int putCode, string putBody) = await SendAsync(http, HttpMethod.Put, url, payload, token).ConfigureAwait(false);
        if (putCode is < 200 or > 299)
            throw Fail("PUT", url, putCode, putBody);
    }

    private static async Task<(int Code, string Body)> SendAsync(
        HttpClient http, HttpMethod method, string url, string? json, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, url);
        if (json != null)
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await http.SendAsync(request, token).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        return ((int)response.StatusCode, body);
    }

    private static void DropInjected(JsonObject obj)
    {
        var drop = new List<string>();
        foreach (KeyValuePair<string, JsonNode?> prop in obj)
        {
            if (prop.Key.Equals("degraded", StringComparison.OrdinalIgnoreCase) ||
                prop.Key.Equals("pending_reboot", StringComparison.OrdinalIgnoreCase))
            {
                drop.Add(prop.Key);
            }
        }

        foreach (string key in drop)
            obj.Remove(key);
    }

    private static bool SubmittedReboot(string body, out bool reboot)
    {
        reboot = false;
        try
        {
            if (JsonNode.Parse(body) is not JsonObject obj || obj["reboot"] is not JsonValue value)
                return false;
            reboot = value.GetValue<bool>();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static InvalidOperationException Fail(string method, string url, int code, string body)
        => new($"{method} {url} failed: HTTP {code}{Environment.NewLine}{Clip(body)}");

    private static string Clip(string body)
    {
        const int max = 4000;
        if (body.Length <= max)
            return body;
        return body[..max] + Environment.NewLine + "...";
    }
}

// ============================================================
// VIRTUAL ROUTER PANEL LAYOUT STORAGE + ROUTE ACTIONS
// ============================================================
using Iceburg.Router.BMD;
using Iceburg.Conversion.Biamp.Tesira;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Iceburg.Database
{
    public static class panleEndpoints
    {
        public static void Map(WebApplication app, Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> requireAllowedDevice, Func<HttpContext, bool> isAdmin, Func<HttpContext, string, bool> canAccessDevice)
        {

            // Keep the existing ICEBURG panel database as the single source of truth.
            var routerPanelsFile = Path.Combine(AppContext.BaseDirectory, "routerpanles.json");

            var routerPanelsApi = app.MapGroup("/api/routerpanels").RequireAuthorization();


            routerPanelsApi.MapGet("/", async () =>
            {
                if (!File.Exists(routerPanelsFile))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(routerPanelsFile)!);
                    await File.WriteAllTextAsync(routerPanelsFile, """{"version":1,"panels":[{"id":"panel-default","name":"Router Panel 1","width":1000,"height":600,"buttons":[]}]}""");
                }
                return Results.File(routerPanelsFile, "application/json");
            });

            routerPanelsApi.MapGet("/export", async () =>
            {
                if (!File.Exists(routerPanelsFile))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(routerPanelsFile)!);
                    await File.WriteAllTextAsync(routerPanelsFile,
                        """{"version":1,"panels":[{"id":"panel-default","name":"Router Panel 1","width":1000,"height":600,"buttons":[]}]}""");
                }

                return Results.File(
                       routerPanelsFile,
                       "application/json",
                       "iceburg-panel-database-" + DateTime.Now.ToString() + ".json");

            });

            routerPanelsApi.MapPost("/", async (HttpRequest request) =>
            {
                try
                {
                    using var document = await JsonDocument.ParseAsync(request.Body);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object ||
                        !root.TryGetProperty("panels", out var panels) ||
                        panels.ValueKind != JsonValueKind.Array)
                        return Results.BadRequest(new { error = "A panels array is required." });

                    if (panels.GetArrayLength() > 100)
                        return Results.BadRequest(new { error = "A maximum of 100 panels is supported." });

                    var normalized = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
                    Directory.CreateDirectory(Path.GetDirectoryName(routerPanelsFile)!);
                    var temporaryFile = routerPanelsFile + ".tmp";
                    await File.WriteAllTextAsync(temporaryFile, normalized);
                    File.Move(temporaryFile, routerPanelsFile, true);
                    return Results.Ok(new { success = true });
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = "The panel configuration is not valid JSON." });
                }
            });


            // Read route indexes from JSON as integers or numeric strings. Videohub indexes
            // are zero-based, so input/output 0 are valid values.
            static bool TryReadRouteIndex(JsonElement element, string propertyName, out int value)
            {
                value = 0;
                if (element.ValueKind != JsonValueKind.Object)
                    return false;

                foreach (var property in element.EnumerateObject())
                {
                    if (!string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (property.Value.ValueKind == JsonValueKind.Number)
                        return property.Value.TryGetInt32(out value) && value >= 0;

                    if (property.Value.ValueKind == JsonValueKind.String &&
                        int.TryParse(property.Value.GetString(), out value))
                        return value >= 0;

                    return false;
                }

                return false;
            }

            static string? TryReadRouteDeviceId(JsonElement element)
            {
                if (element.ValueKind != JsonValueKind.Object)
                    return null;

                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, "deviceId", StringComparison.OrdinalIgnoreCase) &&
                        property.Value.ValueKind == JsonValueKind.String)
                        return property.Value.GetString();
                }

                return null;
            }

            static (bool Success, string? Error, JsonElement? Payload) ParseRouterCommandResult(string raw)
            {
                try
                {
                    using var parsed = JsonDocument.Parse(raw);
                    var root = parsed.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        return (false, "Videohub returned an unexpected response.", null);

                    if (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True)
                        return (true, null, root.Clone());

                    var error = root.TryGetProperty("error", out var errorValue)
                        ? errorValue.GetString()
                        : "Videohub did not confirm the route.";
                    return (false, error, root.Clone());
                }
                catch (JsonException)
                {
                    return (false, string.IsNullOrWhiteSpace(raw) ? "Videohub returned an empty response." : raw, null);
                }
            }

            // A virtual-panel button routes one Videohub input to one output.
            routerPanelsApi.MapPost("/route", async (HttpRequest request, HttpContext context) =>
            {
                try
                {
                    using var document = await JsonDocument.ParseAsync(request.Body);
                    var root = document.RootElement;
                    var deviceId = TryReadRouteDeviceId(root);
                    if (string.IsNullOrWhiteSpace(deviceId) ||
                        !TryReadRouteIndex(root, "input", out var input) ||
                        !TryReadRouteIndex(root, "output", out var output))
                        return Results.BadRequest(new { success = false, error = "A Videohub deviceId and non-negative integer input/output indexes are required." });

                    if (!canAccessDevice(context, deviceId))
                        return Results.Forbid();

                    var router = new BMD_Router();
                    var raw = await router.setroute(deviceId, input.ToString(), output.ToString());
                    var parsed = ParseRouterCommandResult(raw);
                    if (!parsed.Success)
                        return Results.Json(new { success = false, error = parsed.Error, deviceId, input, output, routerResponse = parsed.Payload }, statusCode: StatusCodes.Status502BadGateway);

                    return Results.Ok(new { success = true, deviceId, input, output, routerResponse = parsed.Payload });
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { success = false, error = "Invalid route request JSON." });
                }
            });

            // Execute { routes: [{ deviceId, input, output }, ...] } in order.
            // Validate the entire batch before sending any commands; indexes are zero-based.
            routerPanelsApi.MapPost("/routes", async (HttpRequest request, HttpContext context) =>
            {
                try
                {
                    using var document = await JsonDocument.ParseAsync(request.Body);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object ||
                        !root.TryGetProperty("routes", out var routes) ||
                        routes.ValueKind != JsonValueKind.Array || routes.GetArrayLength() == 0)
                        return Results.BadRequest(new { success = false, error = "Request body must contain a non-empty routes array." });

                    if (routes.GetArrayLength() > 100)
                        return Results.BadRequest(new { success = false, error = "A maximum of 100 routes is supported per button." });

                    var validatedRoutes = new List<(string DeviceId, int Input, int Output)>();
                    var routeNumber = 0;
                    foreach (var route in routes.EnumerateArray())
                    {
                        routeNumber++;
                        var deviceId = TryReadRouteDeviceId(route);
                        if (string.IsNullOrWhiteSpace(deviceId) ||
                            !TryReadRouteIndex(route, "input", out var input) ||
                            !TryReadRouteIndex(route, "output", out var output))
                            return Results.BadRequest(new { success = false, error = $"Route {routeNumber} requires deviceId and non-negative integer input/output indexes." });

                        validatedRoutes.Add((deviceId, input, output));
                    }

                    // Authorize every target before executing any part of the batch.
                    if (validatedRoutes.Any(route => !canAccessDevice(context, route.DeviceId)))
                        return Results.Forbid();

                    var router = new BMD_Router();
                    var results = new List<object>();
                    for (var index = 0; index < validatedRoutes.Count; index++)
                    {
                        var route = validatedRoutes[index];
                        var raw = await router.setroute(route.DeviceId, route.Input.ToString(), route.Output.ToString());
                        var parsed = ParseRouterCommandResult(raw);

                        if (!parsed.Success)
                        {
                            return Results.Json(new
                            {
                                success = false,
                                completed = results.Count,
                                total = validatedRoutes.Count,
                                failedRoute = index + 1,
                                results,
                                error = $"Route {index + 1} failed on router {route.DeviceId}: {parsed.Error}",
                                routerResponse = parsed.Payload
                            }, statusCode: StatusCodes.Status502BadGateway);
                        }

                        results.Add(new
                        {
                            deviceId = route.DeviceId,
                            input = route.Input,
                            output = route.Output,
                            success = true,
                            routerResponse = parsed.Payload
                        });
                    }

                    return Results.Ok(new { success = true, completed = results.Count, total = validatedRoutes.Count, results });
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { success = false, error = "Invalid multi-route request JSON." });
                }
            });

            // ------------------------------------------------------------
            // BIAMP TESIRA CONTROL API (ICEBURG device type 15)
            // Existing Videohub routes above remain unchanged.
            // ------------------------------------------------------------
            var biampApi = app.MapGroup("/api/biamp").RequireAuthorization();

            biampApi.MapGet("/{id}/state", async (string id, HttpContext context,
                [FromServices] ITesiraClientFactory factory, CancellationToken ct) =>
            {
                if (!canAccessDevice(context, id)) return Results.Forbid();
                var client = await factory.GetAsync(id, ct);
                var result = await client.GetAsync("SESSION", "aliases", ct: ct);
                return Results.Ok(new
                {
                    success = result.Ok,
                    deviceId = id,
                    connected = client.IsConnected,
                    response = result.Response,
                    error = result.Error
                });
            });



            biampApi.MapGet("/{id}/value", async (string id,string instance,string attribute,int? channel,HttpContext context,[FromServices] ITesiraClientFactory factory,CancellationToken ct) =>
            {
                if (!canAccessDevice(context, id))
                    return Results.Forbid();

                if (string.IsNullOrWhiteSpace(instance) ||
                    string.IsNullOrWhiteSpace(attribute))
                {
                    return Results.BadRequest(new
                    {
                        success = false,
                        error = "instance and attribute are required."
                    });
                }

                var client = await factory.GetAsync(id, ct);

                // Always query the Tesira DSP directly.
                var result = await client.GetAsync(instance, attribute, channel, ct);

                if (!result.Ok)
                {
                    return Results.Json(new
                    {
                        success = false,
                        response = result.Response,
                        error = result.Error
                    },
                    statusCode: StatusCodes.Status502BadGateway);
                }

                var responseText = result.Response ?? "";

                var match = Regex.Match(
                    responseText,
                    @"""value""\s*:\s*(true|false|-?\d+(?:\.\d+)?)",
                    RegexOptions.IgnoreCase
                );

                if (!match.Success)
                {
                    return Results.Ok(new
                    {
                        success = true,
                        value = (object?)null,
                        response = responseText,
                        error = "Could not parse Boolean or numeric value from Tesira response."
                    });
                }

                var rawValue = match.Groups[1].Value;

                if (bool.TryParse(rawValue, out var boolValue))
                {
                    return Results.Ok(new
                    {
                        success = true,
                        value = (object)boolValue,
                        response = responseText
                    });
                }

                if (double.TryParse(
                    rawValue,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var numericValue))
                {
                    return Results.Ok(new
                    {
                        success = true,
                        value = (object)numericValue.ToString(
                            "0.0",
                            CultureInfo.InvariantCulture),
                        unit = "dBFS",
                        response = responseText
                    });
                }

                return Results.Ok(new
                {
                    success = true,
                    value = (object?)null,
                    response = responseText,
                    error = "Unsupported Tesira value."
                });
            });




            biampApi.MapPost("/{id}/set", async (string id, TesiraSetRequest body,
                HttpContext context, [FromServices] ITesiraClientFactory factory, CancellationToken ct) =>
            {
                if (!canAccessDevice(context, id)) return Results.Forbid();
                if (string.IsNullOrWhiteSpace(body.Instance) || string.IsNullOrWhiteSpace(body.Attribute) ||
                    body.Value is null || body.Value.Contains('\r') || body.Value.Contains('\n'))
                    return Results.BadRequest(new { success = false, error = "A valid instance, attribute, and single-line value are required." });
                var client = await factory.GetAsync(id, ct);
                var result = await client.SetAsync(body.Instance, body.Attribute, body.Value, body.Channel, ct);
                return result.Ok ? Results.Ok(new { success = true, response = result.Response }) :
                    Results.Json(new { success = false, response = result.Response, error = result.Error },
                        statusCode: StatusCodes.Status502BadGateway);
            });

            biampApi.MapPost("/{id}/toggle", async (string id, TesiraControlRequest body,
                HttpContext context, [FromServices] ITesiraClientFactory factory, CancellationToken ct) =>
            {
                if (!canAccessDevice(context, id)) return Results.Forbid();
                if (string.IsNullOrWhiteSpace(body.Instance) || string.IsNullOrWhiteSpace(body.Attribute))
                    return Results.BadRequest(new { success = false, error = "instance and attribute are required." });
                var client = await factory.GetAsync(id, ct);
                var result = await client.ToggleAsync(body.Instance, body.Attribute, body.Channel, ct);
                return result.Ok ? Results.Ok(new { success = true, response = result.Response }) :
                    Results.Json(new { success = false, response = result.Response, error = result.Error },
                        statusCode: StatusCodes.Status502BadGateway);
            });

            biampApi.MapPost("/{id}/subscribe", async (string id, TesiraSubscribeRequest body,
                HttpContext context, [FromServices] ITesiraClientFactory factory, CancellationToken ct) =>
            {
                if (!canAccessDevice(context, id)) return Results.Forbid();
                if (string.IsNullOrWhiteSpace(body.Instance) || string.IsNullOrWhiteSpace(body.Attribute) ||
                    string.IsNullOrWhiteSpace(body.Token))
                    return Results.BadRequest(new { success = false, error = "instance, attribute, and token are required." });
                var client = await factory.GetAsync(id, ct);
                var result = await client.SubscribeAsync(body.Instance, body.Attribute, body.Token,
                    body.Channel, body.RateMs ?? 500, ct);
                return result.Ok ? Results.Ok(new { success = true, response = result.Response }) :
                    Results.Json(new { success = false, response = result.Response, error = result.Error },
                        statusCode: StatusCodes.Status502BadGateway);
            });

            biampApi.MapPost("/{id}/unsubscribe", async (string id, TesiraSubscribeRequest body,
                HttpContext context, [FromServices] ITesiraClientFactory factory, CancellationToken ct) =>
            {
                if (!canAccessDevice(context, id)) return Results.Forbid();
                if (string.IsNullOrWhiteSpace(body.Instance) || string.IsNullOrWhiteSpace(body.Attribute) ||
                    string.IsNullOrWhiteSpace(body.Token))
                    return Results.BadRequest(new { success = false, error = "instance, attribute, and token are required." });
                var client = await factory.GetAsync(id, ct);
                var result = await client.UnsubscribeAsync(body.Instance, body.Attribute, body.Token, body.Channel, ct);
                return result.Ok ? Results.Ok(new { success = true, response = result.Response }) :
                    Results.Json(new { success = false, response = result.Response, error = result.Error },
                        statusCode: StatusCodes.Status502BadGateway);
            });

        }
    }
}
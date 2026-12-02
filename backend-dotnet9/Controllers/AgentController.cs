// Controllers/AgentController.cs

using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using backend_dotnet9.Services;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;

namespace backend_dotnet9.Controllers;

[ApiController]
[Route("api/agent")]
public class AgentController(MongoDbService mongoDb, IConfiguration configuration) : ControllerBase
{
    private const int MaxMessageLength = 2000;
    private const int MaxThreadIdLength = 120;
    private const int MaxToolIterations = 6;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    private static readonly ConcurrentDictionary<string, ThreadCheckpointState> ThreadStates = new();

    private readonly MongoDbService _mongoDb = mongoDb;
    private readonly IConfiguration _configuration = configuration;
    private readonly string? _openRouterApiKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY")
        ?? configuration["OpenRouter:ApiKey"];
    private readonly string _openRouterModel = Environment.GetEnvironmentVariable("OPENROUTER_MODEL")
        ?? configuration["OpenRouter:Model"]
        ?? "meta-llama/llama-3.3-70b-instruct";
    private readonly string? _defaultTenantId = Environment.GetEnvironmentVariable("DEFAULT_TENANT_ID")
        ?? configuration["AgentSettings:DefaultTenantId"];

    public sealed class AgentTurnRequest
    {
        [JsonPropertyName("thread_id")]
        public string? ThreadId { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("decision")]
        public JsonElement? Decision { get; set; }

        [JsonPropertyName("tenant_id")]
        public string? TenantId { get; set; }
    }

    private sealed class ThreadCheckpointState
    {
        public string TenantId { get; set; } = string.Empty;
        public List<Dictionary<string, object?>> Messages { get; set; } = new();
        public PendingBookingInterrupt? PendingInterrupt { get; set; }
    }

    private sealed class PendingBookingInterrupt
    {
        public string ToolCallId { get; set; } = string.Empty;
        public string HouseId { get; set; } = string.Empty;
        public string TenantId { get; set; } = "unknown";
        public string CheckInDate { get; set; } = string.Empty;
        public string CheckOutDate { get; set; } = string.Empty;
    }

    private sealed record ResolvedTenant(
        BsonValue? TenantId,
        string? TenantFullName,
        string? TenantEmail
    );

    private static bool TryParseDecision(JsonElement? decisionElement, out bool approved)
    {
        approved = false;
        if (!decisionElement.HasValue || decisionElement.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return false;
        }

        var elem = decisionElement.Value;
        if (elem.ValueKind == JsonValueKind.String)
        {
            var str = elem.GetString();
            if (str == "approve")
            {
                approved = true;
                return true;
            }
            if (str == "reject")
            {
                approved = false;
                return true;
            }
            return false;
        }

        if (elem.ValueKind == JsonValueKind.Object &&
            elem.TryGetProperty("approved", out var approvedProp) &&
            (approvedProp.ValueKind == JsonValueKind.True || approvedProp.ValueKind == JsonValueKind.False))
        {
            approved = approvedProp.GetBoolean();
            return true;
        }

        return false;
    }

    private async Task<ResolvedTenant> ResolveTenantInfoAsync(string? rawTenantId)
    {
        if (!string.IsNullOrWhiteSpace(rawTenantId) && ObjectId.TryParse(rawTenantId, out var explicitOid))
        {
            var userById = await _mongoDb.RawUsers
                .Find(Builders<BsonDocument>.Filter.Eq("_id", explicitOid))
                .FirstOrDefaultAsync();

            if (userById is not null)
            {
                return new ResolvedTenant(
                    userById["_id"],
                    GetOptionalString(userById, "fullname") ?? GetOptionalString(userById, "fullName") ?? GetOptionalString(userById, "name"),
                    GetOptionalString(userById, "email")
                );
            }

            return new ResolvedTenant(explicitOid, null, null);
        }

        var defaultId = _defaultTenantId?.Trim();
        if (!string.IsNullOrWhiteSpace(defaultId) && ObjectId.TryParse(defaultId, out var defaultOid))
        {
            var defaultUser = await _mongoDb.RawUsers
                .Find(Builders<BsonDocument>.Filter.Eq("_id", defaultOid))
                .FirstOrDefaultAsync();

            return new ResolvedTenant(
                defaultUser is not null ? defaultUser["_id"] : defaultOid,
                defaultUser is not null
                    ? (GetOptionalString(defaultUser, "fullname") ?? GetOptionalString(defaultUser, "fullName") ?? GetOptionalString(defaultUser, "name"))
                    : null,
                defaultUser is not null ? GetOptionalString(defaultUser, "email") : null
            );
        }

        var fallbackUser = await _mongoDb.RawUsers
            .Find(Builders<BsonDocument>.Filter.Empty)
            .FirstOrDefaultAsync();

        if (fallbackUser is not null)
        {
            return new ResolvedTenant(
                fallbackUser["_id"],
                GetOptionalString(fallbackUser, "fullname") ?? GetOptionalString(fallbackUser, "fullName") ?? GetOptionalString(fallbackUser, "name"),
                GetOptionalString(fallbackUser, "email")
            );
        }

        return new ResolvedTenant(null, null, null);
    }

    private static string? GetOptionalString(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return null;
        }
        return val.BsonType == BsonType.ObjectId ? val.AsObjectId.ToString() : val.ToString();
    }

    private static double ParseDouble(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0;
        }

        return val.BsonType switch
        {
            BsonType.Int32 => val.AsInt32,
            BsonType.Int64 => val.AsInt64,
            BsonType.Double => val.AsDouble,
            BsonType.Decimal128 => (double)val.ToDecimal(),
            BsonType.String => double.TryParse(val.AsString, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0,
            _ => 0
        };
    }

    private async Task<BsonDocument?> FindHouseByIdOrCodeAsync(string houseIdentifier)
    {
        if (ObjectId.TryParse(houseIdentifier, out var oid))
        {
            var byId = await _mongoDb.RawHouses
                .Find(Builders<BsonDocument>.Filter.Eq("_id", oid))
                .FirstOrDefaultAsync();
            if (byId is not null)
            {
                return byId;
            }
        }

        return await _mongoDb.RawHouses
            .Find(Builders<BsonDocument>.Filter.Eq("houseCode", houseIdentifier))
            .FirstOrDefaultAsync();
    }

    private async Task<string> ExecuteListHousesAsync(int limit)
    {
        var clampedLimit = Math.Clamp(limit, 1, 25);
        var projection = Builders<BsonDocument>.Projection
            .Include("houseCode")
            .Include("city")
            .Include("state")
            .Include("RentPrice");

        var docs = await _mongoDb.RawHouses
            .Find(Builders<BsonDocument>.Filter.Empty)
            .Project(projection)
            .Limit(clampedLimit)
            .ToListAsync();

        var items = docs.Select(d => new
        {
            _id = d.TryGetValue("_id", out var idVal) && idVal.IsObjectId ? idVal.AsObjectId.ToString() : d.GetValue("_id", BsonNull.Value).ToString(),
            houseCode = GetOptionalString(d, "houseCode"),
            city = GetOptionalString(d, "city"),
            state = GetOptionalString(d, "state"),
            RentPrice = ParseDouble(d, "RentPrice")
        });

        return JsonSerializer.Serialize(items);
    }

    private async Task<(string ToolOutput, string? CreatedBookingId, string? CreatedTenantId)> ExecuteApprovedBookingAsync(
        PendingBookingInterrupt pending,
        string effectiveTenantId
    )
    {
        var houseDoc = await FindHouseByIdOrCodeAsync(pending.HouseId);
        if (houseDoc is null)
        {
            return (
                JsonSerializer.Serialize(new
                {
                    status = "error",
                    message = $"House not found for identifier \"{pending.HouseId}\"."
                }),
                null,
                null
            );
        }

        var hasCheckIn = DateTime.TryParse(
            pending.CheckInDate,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var checkIn
        );
        var hasCheckOut = DateTime.TryParse(
            pending.CheckOutDate,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var checkOut
        );

        var rentalDays = (hasCheckIn && hasCheckOut)
            ? Math.Max(0, (int)Math.Round((checkOut - checkIn).TotalDays))
            : 0;

        var nightlyRate = ParseDouble(houseDoc, "RentPrice");
        var totalAmount = nightlyRate * Math.Max(1, rentalDays);
        var tenantInfo = await ResolveTenantInfoAsync(effectiveTenantId);

        var newId = ObjectId.GenerateNewId();
        var now = DateTime.UtcNow;
        var notificationText = $"Stay {pending.CheckInDate} to {pending.CheckOutDate}";
        if (notificationText.Length > 100)
        {
            notificationText = notificationText[..100];
        }

        var bookingDoc = new BsonDocument
        {
            ["_id"] = newId,
            ["ownerId"] = houseDoc.TryGetValue("ownerId", out var ownerIdVal) ? ownerIdVal : BsonNull.Value,
            ["ownerfullname"] = GetOptionalString(houseDoc, "ownerfullname") ?? (BsonValue)BsonNull.Value,
            ["owneremail"] = GetOptionalString(houseDoc, "owneremail") ?? (BsonValue)BsonNull.Value,
            ["houseId"] = houseDoc["_id"],
            ["houseCode"] = GetOptionalString(houseDoc, "houseCode") ?? (BsonValue)BsonNull.Value,
            ["state"] = GetOptionalString(houseDoc, "state") ?? (BsonValue)BsonNull.Value,
            ["city"] = GetOptionalString(houseDoc, "city") ?? (BsonValue)BsonNull.Value,
            ["street"] = GetOptionalString(houseDoc, "street") ?? (BsonValue)BsonNull.Value,
            ["image"] = GetOptionalString(houseDoc, "image") ?? (BsonValue)BsonNull.Value,
            ["bookedAt"] = now,
            ["ContractInitDay"] = hasCheckIn ? checkIn : now,
            ["leftdays"] = rentalDays,
            ["RentPrice"] = nightlyRate,
            ["initialAmountToPay"] = totalAmount,
            ["paymentStatus"] = "unpaid",
            ["notification"] = notificationText
        };

        if (tenantInfo.TenantId is not null && !tenantInfo.TenantId.IsBsonNull)
        {
            bookingDoc["tenantId"] = tenantInfo.TenantId;
        }
        if (!string.IsNullOrWhiteSpace(tenantInfo.TenantFullName))
        {
            bookingDoc["tenantfullname"] = tenantInfo.TenantFullName;
        }
        if (!string.IsNullOrWhiteSpace(tenantInfo.TenantEmail))
        {
            bookingDoc["tenantemail"] = tenantInfo.TenantEmail;
        }

        await _mongoDb.RawBookings.InsertOneAsync(bookingDoc);

        var bookingIdStr = newId.ToString();
        var tenantIdStr = tenantInfo.TenantId is not null && !tenantInfo.TenantId.IsBsonNull
            ? (tenantInfo.TenantId.IsObjectId ? tenantInfo.TenantId.AsObjectId.ToString() : tenantInfo.TenantId.ToString())
            : null;

        return (
            JsonSerializer.Serialize(new
            {
                status = "created",
                bookingId = bookingIdStr,
                tenantId = tenantIdStr,
                houseCode = GetOptionalString(houseDoc, "houseCode"),
                paymentStatus = "unpaid"
            }),
            bookingIdStr,
            tenantIdStr
        );
    }

    private static List<object> BuildToolDefinitions()
    {
        return new List<object>
        {
            new
            {
                type = "function",
                function = new
                {
                    name = "list_houses",
                    description = "List available rental houses from MongoDB.",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            limit = new
                            {
                                type = "integer",
                                minimum = 1,
                                maximum = 25,
                                description = "Maximum number of houses to return (default 5)"
                            }
                        }
                    }
                }
            },
            new
            {
                type = "function",
                function = new
                {
                    name = "create_booking",
                    description = "Create a house booking in MongoDB after human approval using a house ID or houseCode.",
                    parameters = new
                    {
                        type = "object",
                        required = new[] { "house_id", "check_in_date", "check_out_date" },
                        properties = new
                        {
                            house_id = new { type = "string", description = "House ObjectId or houseCode such as ARTPTO05" },
                            tenant_id = new { type = "string", description = "Tenant User ObjectId if provided, otherwise 'unknown'" },
                            check_in_date = new { type = "string", description = "Check-in date in YYYY-MM-DD format" },
                            check_out_date = new { type = "string", description = "Check-out date in YYYY-MM-DD format" }
                        }
                    }
                }
            }
        };
    }

    private async Task<JsonElement> CallOpenRouterAsync(List<Dictionary<string, object?>> conversationMessages)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = _openRouterModel,
            ["temperature"] = 0,
            ["max_tokens"] = 512,
            ["messages"] = conversationMessages,
            ["tools"] = BuildToolDefinitions()
        };

        var jsonBody = JsonSerializer.Serialize(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _openRouterApiKey);
        request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        using var response = await Http.SendAsync(request);
        var responseText = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"OpenRouter API error ({(int)response.StatusCode}): {responseText}");
        }

        using var doc = JsonDocument.Parse(responseText);
        return doc.RootElement.Clone();
    }

    // POST /api/agent/create-checkout-session
    [HttpPost("create-checkout-session")]
    public async Task<IActionResult> CreateCheckoutSessionViaAgent(
        [FromBody] PaymentsController.CreateCheckoutSessionRequest request
    )
    {
        var payments = new PaymentsController(_mongoDb, _configuration);
        return await payments.CreateCheckoutSession(request);
    }

    // POST /api/agent/turn
    [HttpPost("turn")]
    public async Task<IActionResult> Turn([FromBody] AgentTurnRequest? body)
    {
        string? scopedThreadIdForError = null;
        try
        {
            var hasDecision = body?.Decision is not null &&
                              body.Decision.Value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;

            if (body is null || string.IsNullOrWhiteSpace(body.ThreadId))
            {
                return BadRequest(new { message = "thread_id is required" });
            }

            var trimmedThreadId = body.ThreadId.Trim();
            if (trimmedThreadId.Length > MaxThreadIdLength)
            {
                return BadRequest(new { message = $"thread_id exceeds {MaxThreadIdLength} character limit" });
            }

            if (body.Message is not null && body.Message.Length > MaxMessageLength)
            {
                return BadRequest(new { message = $"message exceeds {MaxMessageLength} character limit" });
            }

            var trimmedMessage = body.Message?.Trim() ?? string.Empty;
            if (!hasDecision && string.IsNullOrWhiteSpace(trimmedMessage))
            {
                return BadRequest(new { message = "message is required when decision is not provided" });
            }

            bool approved = false;
            if (hasDecision && !TryParseDecision(body.Decision, out approved))
            {
                return BadRequest(new
                {
                    message = "Invalid decision payload. Expected \"approve\", \"reject\", or { approved: boolean }."
                });
            }

            if (string.IsNullOrWhiteSpace(_openRouterApiKey))
            {
                return StatusCode(500, new { message = "OPENROUTER_API_KEY is required to initialize the rental agent." });
            }

            // Resolve tenant context (from header/claim if present, or resolveTenantInfo fallback)
            var headerTenantId = Request.Headers["X-Tenant-Id"].FirstOrDefault()?.Trim();
            var verifiedTenantId = !string.IsNullOrWhiteSpace(headerTenantId)
                ? headerTenantId
                : body.TenantId?.Trim();

            if (string.IsNullOrWhiteSpace(verifiedTenantId) || !ObjectId.TryParse(verifiedTenantId, out _))
            {
                var resolved = await ResolveTenantInfoAsync(verifiedTenantId);
                verifiedTenantId = resolved.TenantId is not null && !resolved.TenantId.IsBsonNull
                    ? (resolved.TenantId.IsObjectId ? resolved.TenantId.AsObjectId.ToString() : resolved.TenantId.ToString())
                    : null;
            }

            if (string.IsNullOrWhiteSpace(verifiedTenantId))
            {
                Console.Error.WriteLine("Rejected agent turn due to missing tenant context");
                return Unauthorized(new { message = "Authenticated tenant context required" });
            }

            var scopedThreadId = trimmedThreadId.StartsWith($"{verifiedTenantId}::", StringComparison.Ordinal)
                ? trimmedThreadId
                : $"{verifiedTenantId}::{trimmedThreadId}";
            scopedThreadIdForError = scopedThreadId;

            var state = ThreadStates.GetOrAdd(scopedThreadId, _ => new ThreadCheckpointState
            {
                TenantId = verifiedTenantId,
                Messages = new List<Dictionary<string, object?>>
                {
                    new()
                    {
                        ["role"] = "system",
                        ["content"] = "You are a concise rental assistant. Use list_houses for lookups and create_booking when asked to book a house."
                    }
                }
            });

            if (!string.IsNullOrEmpty(state.TenantId) && state.TenantId != verifiedTenantId)
            {
                return StatusCode(403, new { message = "Forbidden: thread belongs to another tenant" });
            }

            string? createdBookingId = null;
            string? createdTenantId = null;

            if (hasDecision)
            {
                if (state.PendingInterrupt is null)
                {
                    return Conflict(new { message = "No interrupted workflow found for this thread to resume" });
                }

                var pending = state.PendingInterrupt;
                state.PendingInterrupt = null;

                string toolResultJson;
                if (!approved)
                {
                    toolResultJson = JsonSerializer.Serialize(new
                    {
                        status = "rejected",
                        message = "Booking creation was rejected by the user; no database record was created."
                    });
                }
                else
                {
                    var (bookingJson, bId, tId) = await ExecuteApprovedBookingAsync(pending, verifiedTenantId);
                    toolResultJson = bookingJson;
                    createdBookingId = bId;
                    createdTenantId = tId;
                }

                state.Messages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = pending.ToolCallId,
                    ["content"] = toolResultJson
                });
            }
            else
            {
                state.Messages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = trimmedMessage
                });
            }

            for (var step = 0; step < MaxToolIterations; step++)
            {
                var completion = await CallOpenRouterAsync(state.Messages);
                var messageElem = completion
                    .GetProperty("choices")[0]
                    .GetProperty("message");

                var assistantContent = messageElem.TryGetProperty("content", out var contentProp) &&
                                       contentProp.ValueKind == JsonValueKind.String
                    ? contentProp.GetString() ?? string.Empty
                    : string.Empty;

                var hasToolCalls = messageElem.TryGetProperty("tool_calls", out var toolCallsProp) &&
                                   toolCallsProp.ValueKind == JsonValueKind.Array &&
                                   toolCallsProp.GetArrayLength() > 0;

                if (!hasToolCalls)
                {
                    state.Messages.Add(new Dictionary<string, object?>
                    {
                        ["role"] = "assistant",
                        ["content"] = assistantContent
                    });

                    var responsePayload = new Dictionary<string, object?>
                    {
                        ["thread_id"] = scopedThreadId,
                        ["status"] = "completed",
                        ["interrupts"] = Array.Empty<object>(),
                        ["reply"] = assistantContent
                    };

                    if (!string.IsNullOrEmpty(createdBookingId))
                    {
                        responsePayload["booking_id"] = createdBookingId;
                    }
                    if (!string.IsNullOrEmpty(createdTenantId))
                    {
                        responsePayload["tenant_id"] = createdTenantId;
                    }

                    return Ok(responsePayload);
                }

                // Store assistant tool_calls message in history
                var serializedToolCalls = JsonSerializer.Deserialize<List<object>>(toolCallsProp.GetRawText()) ?? new List<object>();
                state.Messages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "assistant",
                    ["content"] = assistantContent,
                    ["tool_calls"] = serializedToolCalls
                });

                foreach (var toolCall in toolCallsProp.EnumerateArray())
                {
                    var callId = toolCall.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                    var fnElem = toolCall.GetProperty("function");
                    var fnName = fnElem.GetProperty("name").GetString() ?? string.Empty;
                    var rawArgs = fnElem.TryGetProperty("arguments", out var argsProp) && argsProp.ValueKind == JsonValueKind.String
                        ? argsProp.GetString() ?? "{}"
                        : "{}";

                    using var argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(rawArgs) ? "{}" : rawArgs);
                    var argsRoot = argsDoc.RootElement;

                    if (fnName == "list_houses")
                    {
                        var limit = 5;
                        if (argsRoot.TryGetProperty("limit", out var limitProp) && limitProp.TryGetInt32(out var parsedLimit))
                        {
                            limit = parsedLimit;
                        }

                        var housesJson = await ExecuteListHousesAsync(limit);
                        state.Messages.Add(new Dictionary<string, object?>
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = callId,
                            ["content"] = housesJson
                        });
                    }
                    else if (fnName == "create_booking")
                    {
                        var houseId = argsRoot.TryGetProperty("house_id", out var hProp) ? hProp.GetString() ?? string.Empty : string.Empty;
                        var argTenantId = argsRoot.TryGetProperty("tenant_id", out var tProp) ? tProp.GetString() ?? "unknown" : "unknown";
                        var checkIn = argsRoot.TryGetProperty("check_in_date", out var ciProp) ? ciProp.GetString() ?? string.Empty : string.Empty;
                        var checkOut = argsRoot.TryGetProperty("check_out_date", out var coProp) ? coProp.GetString() ?? string.Empty : string.Empty;

                        var effectiveTenant = !string.IsNullOrWhiteSpace(verifiedTenantId) ? verifiedTenantId : argTenantId;

                        state.PendingInterrupt = new PendingBookingInterrupt
                        {
                            ToolCallId = callId,
                            HouseId = houseId,
                            TenantId = effectiveTenant,
                            CheckInDate = checkIn,
                            CheckOutDate = checkOut
                        };

                        return Ok(new
                        {
                            thread_id = scopedThreadId,
                            status = "interrupted",
                            interrupts = new object[]
                            {
                                new
                                {
                                    action = "create_booking",
                                    args = new
                                    {
                                        house_id = houseId,
                                        tenant_id = effectiveTenant,
                                        check_in_date = checkIn,
                                        check_out_date = checkOut
                                    }
                                }
                            },
                            reply = string.Empty
                        });
                    }
                    else
                    {
                        state.Messages.Add(new Dictionary<string, object?>
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = callId,
                            ["content"] = JsonSerializer.Serialize(new { error = $"Unknown tool: {fnName}" })
                        });
                    }
                }
            }

            return Ok(new
            {
                thread_id = scopedThreadId,
                status = "completed",
                interrupts = Array.Empty<object>(),
                reply = "Reached maximum tool execution steps."
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to process agent turn (thread={scopedThreadIdForError}): {ex}");
            return StatusCode(500, new { message = "Failed to process agent turn" });
        }
    }
}
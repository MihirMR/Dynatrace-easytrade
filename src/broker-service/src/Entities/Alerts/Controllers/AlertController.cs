using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using EasyTrade.BrokerService.Entities.Alerts.DTO;
using EasyTrade.BrokerService.Entities.Alerts.Repository;
using EasyTrade.BrokerService.Entities.Alerts.Service;
using EasyTrade.BrokerService.ExceptionHandling;
using EasyTrade.BrokerService.Helpers.FeatureFlags;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.Extensions.Options;

namespace EasyTrade.BrokerService.Entities.Alerts.Controllers
{
    /// <summary>
    /// Price and profit/loss alerts of the Portfolio Insights demo feature. Every action passes
    /// straight through to <see cref="IAlertService"/>. The class-level
    /// <see cref="PortfolioInsightsFeatureGate"/> answers 403 <c>{"error":"feature_disabled"}</c>
    /// before model binding while the feature is off, and <see cref="BrokerExceptionFilter"/>
    /// maps the service's exceptions to <see cref="ErrorResponse"/> bodies.
    /// </summary>
    [ApiController]
    [Route("v1/alerts")]
    [TypeFilter(typeof(BrokerExceptionFilter))]
    [ServiceFilter(typeof(PortfolioInsightsFeatureGate))]
    public class AlertController(IAlertService alertService) : ControllerBase
    {
        /// <summary>
        /// Create a TARGET_PRICE or PROFIT_LOSS alert for an account
        /// </summary>
        /// <param name="request">Alert account, type, instrument, direction and threshold</param>
        /// <param name="cancellationToken">Request abort token, passed to the service</param>
        /// <returns>The created alert, enabled and not yet triggered</returns>
        [ProducesResponseType(typeof(AlertDTO), StatusCodes.Status201Created)]
        // ApiExplorer keeps one response type per status code, so the description names both.
        [ProducesResponseType(
            typeof(ErrorResponse),
            StatusCodes.Status400BadRequest,
            Description = nameof(ErrorResponse)
                + " when a create rule rejects the alert; "
                + nameof(ValidationProblemDetails)
                + " (application/problem+json) when the body cannot bind, such as malformed"
                + " JSON, a member value that does not convert to its type, a threshold"
                + " token outside the exact decimal grammar and domain, a member name given"
                + " twice in one JSON object or a body over the 16384-byte budget"
        )]
        [ProducesResponseType(
            typeof(FeatureDisabledResponse),
            StatusCodes.Status403Forbidden,
            "application/json"
        )]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
        [HttpPost]
        public async Task<ActionResult<AlertDTO>> CreateAlert(
            [FromBody] CreateAlertDTO request,
            CancellationToken cancellationToken
        )
        {
            AlertDTO alert = await alertService.CreateAlertAsync(request, cancellationToken);
            // Not CreatedAtAction: there is no GET-by-id route, so no Location header is sent.
            return StatusCode(StatusCodes.Status201Created, alert);
        }

        /// <summary>
        /// Get every alert of an account, newest first
        /// </summary>
        /// <param name="accountId">Account ID</param>
        /// <param name="cancellationToken">Request abort token, passed to the service</param>
        /// <returns>Alerts of the account</returns>
        [ProducesResponseType(typeof(AlertsResultDTO), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(
            typeof(FeatureDisabledResponse),
            StatusCodes.Status403Forbidden,
            "application/json"
        )]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
        [HttpGet]
        public async Task<AlertsResultDTO> GetAlerts(
            [FromQuery, BindRequired] Guid accountId,
            CancellationToken cancellationToken
        )
        {
            IEnumerable<AlertDTO> alerts = await alertService.GetAlertsAsync(
                accountId,
                cancellationToken
            );
            return AlertMapper.ToResult(alerts);
        }

        /// <summary>
        /// Get the triggered alerts of an account, most recently triggered first
        /// </summary>
        /// <param name="accountId">Account ID</param>
        /// <param name="unacknowledged">When true, only notifications not yet acknowledged</param>
        /// <param name="cancellationToken">Request abort token, passed to the service</param>
        /// <returns>Triggered alerts of the account</returns>
        [ProducesResponseType(typeof(AlertsResultDTO), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(
            typeof(FeatureDisabledResponse),
            StatusCodes.Status403Forbidden,
            "application/json"
        )]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
        [HttpGet("notifications")]
        public async Task<AlertsResultDTO> GetNotifications(
            [FromQuery, BindRequired] Guid accountId,
            // Each supplied value must be a boolean; a blank one is not an omitted filter.
            [FromQuery, ModelBinder(typeof(UnacknowledgedFilterBinder))]
                bool? unacknowledged,
            CancellationToken cancellationToken
        )
        {
            IEnumerable<AlertDTO> notifications = await alertService.GetNotificationsAsync(
                accountId,
                unacknowledged == true,
                cancellationToken
            );
            return AlertMapper.ToResult(notifications);
        }

        /// <summary>
        /// Enable or disable an alert; enabling re-arms it and clears its trigger data
        /// </summary>
        /// <param name="id">Alert ID</param>
        /// <param name="request">The enabled value to set</param>
        /// <param name="cancellationToken">Request abort token, passed to the service</param>
        /// <returns>The alert as this update wrote it</returns>
        [ProducesResponseType(typeof(AlertDTO), StatusCodes.Status200OK)]
        // ApiExplorer keeps one response type per status code, so the description names both.
        [ProducesResponseType(
            typeof(ErrorResponse),
            StatusCodes.Status400BadRequest,
            Description = nameof(ErrorResponse)
                + " when enabled is missing or null; "
                + nameof(ValidationProblemDetails)
                + " (application/problem+json) when the body cannot bind, such as malformed"
                + " JSON, an enabled value that is not a JSON boolean, a member name given"
                + " twice in one JSON object or a body over the 16384-byte budget"
        )]
        [ProducesResponseType(
            typeof(FeatureDisabledResponse),
            StatusCodes.Status403Forbidden,
            "application/json"
        )]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
        [HttpPatch("{id:guid}")]
        public async Task<AlertDTO> UpdateAlert(
            Guid id,
            [FromBody] UpdateAlertDTO request,
            CancellationToken cancellationToken
        )
        {
            return await alertService.UpdateEnabledAsync(id, request, cancellationToken);
        }

        /// <summary>
        /// Delete an alert together with its notification
        /// </summary>
        /// <param name="id">Alert ID</param>
        /// <param name="cancellationToken">Request abort token, passed to the service</param>
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(
            typeof(FeatureDisabledResponse),
            StatusCodes.Status403Forbidden,
            "application/json"
        )]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> DeleteAlert(Guid id, CancellationToken cancellationToken)
        {
            await alertService.DeleteAlertAsync(id, cancellationToken);
            return NoContent();
        }

        /// <summary>
        /// Acknowledge the notification of the alert's current arming; an alert whose current
        /// arming has not triggered is left unchanged
        /// </summary>
        /// <param name="id">Alert ID</param>
        /// <param name="cancellationToken">Request abort token, passed to the service</param>
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(
            typeof(FeatureDisabledResponse),
            StatusCodes.Status403Forbidden,
            "application/json"
        )]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
        [HttpPost("{id:guid}/acknowledge")]
        public async Task<IActionResult> AcknowledgeAlert(
            Guid id,
            CancellationToken cancellationToken
        )
        {
            await alertService.AcknowledgeAlertAsync(id, cancellationToken);
            return NoContent();
        }

        /// <summary>
        /// Gives <c>PATCH</c> and <c>DELETE /v1/alerts/notifications</c> routing's 404, as any id
        /// segment that is not a GUID gets, instead of 405.
        /// </summary>
        /// <remarks>
        /// <c>notifications</c> stands where the <c>{id:guid}</c> segment of
        /// <see cref="UpdateAlert"/> and <see cref="DeleteAlert"/> does. Routing's
        /// <c>DfaMatcherBuilder</c> drops those endpoints from the literal's node, because the
        /// literal can never satisfy the GUID constraint, so only <see cref="GetNotifications"/>
        /// remains there, and <see cref="HttpMethodMatcherPolicy"/> would answer PATCH and DELETE
        /// with 405 and <c>Allow: GET</c>. This policy runs first, on that node only, and sends
        /// those two methods to the matcher's exit: no endpoint is selected, so the response is
        /// the plain 404 without an <c>Allow</c> header, and the feature gate, a filter of the
        /// selected endpoint, never runs, whether the feature is on or off. Every other method
        /// continues on one edge to <see cref="HttpMethodMatcherPolicy"/>, which selects the
        /// action for GET and answers 405 with <c>Allow: GET</c> to the rest.
        /// </remarks>
        public sealed class NotificationsMatcherPolicy : MatcherPolicy, INodeBuilderPolicy
        {
            // The methods of UpdateAlert and DeleteAlert, whose {id:guid} segment the
            // notifications literal fills; case-insensitive, as HttpMethodMatcherPolicy compares.
            private static readonly FrozenSet<string> IdRouteMethods = FrozenSet.ToFrozenSet(
                [HttpMethods.Patch, HttpMethods.Delete],
                StringComparer.OrdinalIgnoreCase
            );

            // The state of the one edge, and its label in the matcher's debug graph.
            private const string OtherMethodsEdge = "other methods";

            /// <summary>
            /// One ahead of <see cref="HttpMethodMatcherPolicy"/>, whose order is -1000, so the
            /// two methods never reach its 405 endpoint.
            /// </summary>
            public override int Order => -1001;

            /// <summary>
            /// True for a node whose endpoints are all <see cref="GetNotifications"/>, the
            /// <c>notifications</c> literal's node; every other node keeps the framework's method
            /// handling.
            /// </summary>
            public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
            {
                // All holds for an empty list too, and an empty node is no notifications node.
                return endpoints.Count > 0 && endpoints.All(IsGetNotifications);
            }

            /// <summary>
            /// One edge with every endpoint, so <see cref="HttpMethodMatcherPolicy"/> still
            /// handles the methods this policy does not send to the exit.
            /// </summary>
            public IReadOnlyList<PolicyNodeEdge> GetEdges(IReadOnlyList<Endpoint> endpoints)
            {
                return [new PolicyNodeEdge(OtherMethodsEdge, endpoints)];
            }

            /// <summary>
            /// PATCH and DELETE, in any case, go to <paramref name="exitDestination"/>; every
            /// other method goes to the one edge <see cref="GetEdges"/> built.
            /// </summary>
            public PolicyJumpTable BuildJumpTable(
                int exitDestination,
                IReadOnlyList<PolicyJumpTableEdge> edges
            )
            {
                return new IdRouteMethodJumpTable(edges.Single().Destination, exitDestination);
            }

            // MVC puts each action's descriptor in its endpoint's metadata.
            private static bool IsGetNotifications(Endpoint endpoint)
            {
                ControllerActionDescriptor? action =
                    endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
                return action is not null
                    && action.ControllerTypeInfo.AsType() == typeof(AlertController)
                    && action.MethodInfo.Name == nameof(GetNotifications);
            }

            private sealed class IdRouteMethodJumpTable(int edgeDestination, int exitDestination)
                : PolicyJumpTable
            {
                public override int GetDestination(HttpContext httpContext)
                {
                    return IdRouteMethods.Contains(httpContext.Request.Method)
                        ? exitDestination
                        : edgeDestination;
                }
            }
        }

        /// <summary>
        /// Reads the two alert request bodies, <see cref="CreateAlertDTO"/> and
        /// <see cref="UpdateAlertDTO"/>, and no other type, so every other endpoint keeps MVC's own
        /// JSON formatter. It binds as that formatter does, over the application's
        /// <see cref="JsonOptions"/>, and adds two binding failures, each answered by
        /// <c>[ApiController]</c>'s automatic 400 problem response:
        /// <list type="bullet">
        /// <item>A member name given twice in one JSON object, in any letter case, compared after
        /// unescaping, at any depth and whether or not the bound type declares it: the model-state
        /// error sits at the second occurrence's JSON path, such as <c>$.type</c>,
        /// <c>$.meta.k</c> or <c>$['na me']</c>, instead of the last value silently winning. A
        /// body that is not well-formed JSON gets the framework's own error instead.</item>
        /// <item>A body of more than <see cref="BodyBudgetBytes"/>: a declared
        /// <c>Content-Length</c> over the budget fails without the body being read, and an
        /// undeclared (chunked) body fails once the server, whose request body limit this
        /// formatter lowers to the budget, or else this formatter's own read has counted the byte
        /// past it; for a chunked body the server counts the chunk framing as well. The rest of
        /// the body stays unread, so an HTTP/1.x response carries <c>Connection: close</c>.</item>
        /// </list>
        /// It runs during model binding, so the class-level
        /// <see cref="PortfolioInsightsFeatureGate"/> answers before it reads anything.
        /// </summary>
        public sealed class AlertBodyInputFormatter(
            IOptions<JsonOptions> jsonOptions,
            ILogger<SystemTextJsonInputFormatter> logger
        ) : SystemTextJsonInputFormatter(ApplicationOptions(jsonOptions), logger)
        {
            /// <summary>
            /// The largest alert request body read, in bytes: far above any create or update
            /// body, and below the reverse proxy's 1 MB body limit, so a bound holds where the
            /// broker is reached directly as well.
            /// </summary>
            public const long BodyBudgetBytes = 16 * 1024;

            // One byte past the budget: a read that fills it proves the body is over the budget,
            // and the rewindable copy of the body never grows beyond it or leaves memory.
            private const int BufferedBodyBytes = (int)BodyBudgetBytes + 1;

            private static readonly string OverBudgetMessage =
                $"The request body must not be larger than {BodyBudgetBytes} bytes.";

            // The characters that make System.Text.Json write a member name in a path in its
            // bracket form, $['name'], instead of as .name.
            private static readonly SearchValues<char> BracketedNameCharacters =
                SearchValues.Create(". '/\"[]()\t\n\r\f\b\\\u0085\u2028\u2029");

            protected override bool CanReadType(Type type)
            {
                return type == typeof(CreateAlertDTO) || type == typeof(UpdateAlertDTO);
            }

            public override async Task<InputFormatterResult> ReadAsync(
                InputFormatterContext context
            )
            {
                ArgumentNullException.ThrowIfNull(context);
                HttpRequest request = context.HttpContext.Request;

                // The server stops counting at the budget too, so neither the read below nor the
                // drain of a body this formatter refuses goes past it. A smaller limit stays, and
                // a read-only one means the body is already being read and its limit is fixed.
                IHttpMaxRequestBodySizeFeature? bodySize =
                    context.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (
                    bodySize is { IsReadOnly: false, MaxRequestBodySize: null or > BodyBudgetBytes }
                )
                {
                    bodySize.MaxRequestBodySize = BodyBudgetBytes;
                }

                if (request.ContentLength > BodyBudgetBytes)
                {
                    return OverBudget(context);
                }

                byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferedBodyBytes);
                try
                {
                    // Rewindable, so the binding read starts where the scan's read did.
                    request.EnableBuffering(BufferedBodyBytes, BufferedBodyBytes);
                    long start = request.Body.Position;
                    int length = await request.Body.ReadAtLeastAsync(
                        buffer.AsMemory(0, BufferedBodyBytes),
                        BufferedBodyBytes,
                        throwOnEndOfStream: false,
                        context.HttpContext.RequestAborted
                    );
                    if (length > BodyBudgetBytes)
                    {
                        // The budget holds where no server limit counted the body as well.
                        return OverBudget(context);
                    }

                    if (FindRepeatedMember(context, buffer, length) is (string path, string name))
                    {
                        context.ModelState.TryAddModelError(path, RepeatedMemberMessage(name));
                        return InputFormatterResult.Failure();
                    }

                    request.Body.Seek(start, SeekOrigin.Begin);
                    return await base.ReadAsync(context);
                }
                catch (BadHttpRequestException exception)
                    when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
                {
                    // The server's limit cut an undeclared body short. Any other bad request
                    // stays the server's to answer.
                    return OverBudget(context);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            // The application's JSON options, the ones MVC's own formatter reads with.
            private static JsonOptions ApplicationOptions(IOptions<JsonOptions> jsonOptions)
            {
                ArgumentNullException.ThrowIfNull(jsonOptions);
                return jsonOptions.Value;
            }

            // The error sits at the model's own key, as the framework records a body failure
            // that has no JSON path. The rest of the body stays unread, so the server cannot
            // drain it and closes the connection after the response. An HTTP/1.x response says
            // so, and the client then sends its next request on a new connection instead of the
            // closed one; HTTP/2 and HTTP/3 forbid the header.
            private static InputFormatterResult OverBudget(InputFormatterContext context)
            {
                HttpContext httpContext = context.HttpContext;
                string protocol = httpContext.Request.Protocol;
                if (HttpProtocol.IsHttp10(protocol) || HttpProtocol.IsHttp11(protocol))
                {
                    httpContext.Response.Headers.Connection = "close";
                }
                context.ModelState.TryAddModelError(context.ModelName, OverBudgetMessage);
                return InputFormatterResult.Failure();
            }

            private static string RepeatedMemberMessage(string name)
            {
                return $"The member '{name}' is repeated in its object; each member name may "
                    + "appear only once, in any letter case.";
            }

            // The first member name an object of the body repeats, with the JSON path of its
            // second occurrence. Null when every object names each member once, or when the body
            // is not text in an encoding this formatter reads, or not well-formed JSON within the
            // serializer's comment, trailing-comma and depth settings: the binding read then
            // fails as the framework does.
            private (string Path, string Name)? FindRepeatedMember(
                InputFormatterContext context,
                byte[] buffer,
                int length
            )
            {
                Encoding? encoding = SelectCharacterEncoding(context);
                if (encoding is null)
                {
                    return null;
                }

                ReadOnlySpan<byte> body = buffer.AsSpan(0, length);
                byte[]? transcoded = null;
                if (encoding.CodePage != Encoding.UTF8.CodePage)
                {
                    // The bytes the serializer reads: MVC transcodes such a body to UTF-8.
                    try
                    {
                        transcoded = Encoding.UTF8.GetBytes(encoding.GetString(body));
                    }
                    catch (DecoderFallbackException)
                    {
                        return null;
                    }
                }

                ReadOnlySpan<byte> json = transcoded ?? body;
                // The serializer skips a leading byte order mark; the reader does not.
                if (json.StartsWith(Encoding.UTF8.Preamble))
                {
                    json = json[Encoding.UTF8.Preamble.Length..];
                }

                JsonReaderOptions readerOptions = new()
                {
                    CommentHandling = SerializerOptions.ReadCommentHandling,
                    AllowTrailingCommas = SerializerOptions.AllowTrailingCommas,
                    MaxDepth = SerializerOptions.MaxDepth,
                };
                try
                {
                    return ScanForRepeatedMember(json, readerOptions);
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            private static (string Path, string Name)? ScanForRepeatedMember(
                ReadOnlySpan<byte> json,
                JsonReaderOptions options
            )
            {
                Utf8JsonReader reader = new(json, options);
                // The objects and arrays the reader is inside, outermost first.
                List<JsonContainer> open = [];
                while (reader.Read())
                {
                    switch (reader.TokenType)
                    {
                        case JsonTokenType.StartObject
                        or JsonTokenType.StartArray:
                            bool isObject = reader.TokenType == JsonTokenType.StartObject;
                            open.Add(
                                open.Count == 0
                                    ? new JsonContainer(isObject, null, -1)
                                    : open[^1].OpenChild(isObject)
                            );
                            break;
                        case JsonTokenType.EndObject
                        or JsonTokenType.EndArray:
                            open.RemoveAt(open.Count - 1);
                            break;
                        case JsonTokenType.PropertyName:
                            string name = ReadMemberName(ref reader);
                            if (!open[^1].AddMember(name))
                            {
                                return (MemberPath(open, name), name);
                            }
                            break;
                        default:
                            // A scalar value, which a root scalar has no container for.
                            if (open.Count > 0)
                            {
                                open[^1].AddScalar();
                            }
                            break;
                    }
                }
                return null;
            }

            // The name unescaped. GetString rejects a name that is not valid UTF-8, which the
            // serializer binds by skipping it as an unknown member, and an escaped lone
            // surrogate; such a name is read with each invalid sequence as U+FFFD and each
            // escape decoded, a lone surrogate as that char, so the scan goes on past it.
            private static string ReadMemberName(ref Utf8JsonReader reader)
            {
                try
                {
                    return reader.GetString()!;
                }
                catch (InvalidOperationException)
                {
                    return UnescapeLeniently(reader.ValueSpan);
                }
            }

            // The reader has checked every escape's syntax. Decoding never merges an ASCII byte
            // into an invalid sequence, so each backslash and its escape survive it.
            private static string UnescapeLeniently(ReadOnlySpan<byte> rawName)
            {
                string text = Encoding.UTF8.GetString(rawName);
                StringBuilder name = new(text.Length);
                for (int i = 0; i < text.Length; i++)
                {
                    if (text[i] != '\\')
                    {
                        name.Append(text[i]);
                        continue;
                    }

                    i++;
                    if (text[i] == 'u')
                    {
                        name.Append(
                            (char)
                                ushort.Parse(
                                    text.AsSpan(i + 1, 4),
                                    NumberStyles.AllowHexSpecifier,
                                    CultureInfo.InvariantCulture
                                )
                        );
                        i += 4;
                        continue;
                    }

                    name.Append(
                        text[i] switch
                        {
                            'b' => '\b',
                            'f' => '\f',
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            // '"', '\\' and '/' stand for themselves.
                            char escaped => escaped,
                        }
                    );
                }
                return name.ToString();
            }

            // The path System.Text.Json reports for the member: $, each open container as its
            // parent addresses it, then the member.
            private static string MemberPath(List<JsonContainer> open, string name)
            {
                StringBuilder path = new("$");
                foreach (JsonContainer container in open)
                {
                    if (container.MemberName is string member)
                    {
                        AppendMember(path, member);
                    }
                    else if (container.ElementIndex >= 0)
                    {
                        path.Append(CultureInfo.InvariantCulture, $"[{container.ElementIndex}]");
                    }
                }
                AppendMember(path, name);
                return path.ToString();
            }

            // As System.Text.Json writes it: .name, or ['name'], with the name as is, when it
            // holds one of the bracketed-name characters.
            private static void AppendMember(StringBuilder path, string name)
            {
                if (name.AsSpan().ContainsAny(BracketedNameCharacters))
                {
                    path.Append("['").Append(name).Append("']");
                }
                else
                {
                    path.Append('.').Append(name);
                }
            }

            /// <summary>
            /// An object or array the scan is inside: how its parent addresses it and, for an
            /// object, the member names read so far.
            /// </summary>
            private sealed class JsonContainer(bool isObject, string? memberName, int elementIndex)
            {
                private HashSet<string>? _memberNames;
                private string? _currentMember;
                private int _elementCount;

                /// <summary>The parent object's member holding this container.</summary>
                public string? MemberName { get; } = memberName;

                /// <summary>
                /// The container's index in its parent array; -1 in an object and for the root.
                /// </summary>
                public int ElementIndex { get; } = elementIndex;

                /// <summary>
                /// Records a member of this object; false when the object already has one of that
                /// name, in any letter case.
                /// </summary>
                public bool AddMember(string name)
                {
                    _currentMember = name;
                    _memberNames ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    return _memberNames.Add(name);
                }

                /// <summary>
                /// The container starting as this object's current member's value, or as this
                /// array's next element.
                /// </summary>
                public JsonContainer OpenChild(bool childIsObject)
                {
                    return isObject
                        ? new JsonContainer(childIsObject, _currentMember, -1)
                        : new JsonContainer(childIsObject, null, _elementCount++);
                }

                /// <summary>A scalar value: in an array, it takes the next element index.</summary>
                public void AddScalar()
                {
                    if (!isObject)
                    {
                        _elementCount++;
                    }
                }
            }
        }

        /// <summary>
        /// Puts <see cref="AlertBodyInputFormatter"/> first among MVC's input formatters, so the
        /// two alert request bodies bind through it whatever formatters other setups add.
        /// </summary>
        public sealed class AlertBodyInputFormatterSetup(
            IOptions<JsonOptions> jsonOptions,
            ILogger<SystemTextJsonInputFormatter> logger
        ) : IConfigureOptions<MvcOptions>
        {
            public void Configure(MvcOptions options)
            {
                ArgumentNullException.ThrowIfNull(options);
                options.InputFormatters.Insert(0, new AlertBodyInputFormatter(jsonOptions, logger));
            }
        }

        /// <summary>
        /// Binds the optional <c>unacknowledged</c> filter of <see cref="GetNotifications"/>
        /// strictly. MVC's default binder turns a supplied empty or whitespace-only value into
        /// <c>null</c>, which reads as omitted, and converts only the first of repeated values.
        /// Here every supplied value must be a boolean; otherwise the parameter gets a model-state
        /// error, so <c>[ApiController]</c> answers with its automatic 400 problem response.
        /// <list type="bullet">
        /// <item>Omitted: no result, so the value stays <c>null</c>.</item>
        /// <item>Every value <c>true</c> or <c>false</c>, in any case and with surrounding
        /// whitespace: the first value, as MVC binds a repeated scalar.</item>
        /// <item>Any value anything else, empty and whitespace-only included: the framework's
        /// invalid-value message naming the first such value, as that value alone gets, while
        /// model state records the whole supplied value as the attempted value.</item>
        /// </list>
        /// </summary>
        private sealed class UnacknowledgedFilterBinder : IModelBinder
        {
            public Task BindModelAsync(ModelBindingContext bindingContext)
            {
                string modelName = bindingContext.ModelName;
                ValueProviderResult supplied = bindingContext.ValueProvider.GetValue(modelName);
                if (supplied == ValueProviderResult.None)
                {
                    return Task.CompletedTask;
                }

                bindingContext.ModelState.SetModelValue(modelName, supplied);
                bool? first = null;
                foreach (string? value in supplied.Values)
                {
                    // bool.TryParse ignores case and surrounding whitespace, and rejects an empty
                    // or whitespace-only value.
                    if (!bool.TryParse(value, out bool parsed))
                    {
                        ModelBindingMessageProvider messages = bindingContext
                            .ModelMetadata
                            .ModelBindingMessageProvider;
                        bindingContext.ModelState.TryAddModelError(
                            modelName,
                            // The rejected value itself: the joined supplied value would leave
                            // out an empty one.
                            messages.NonPropertyAttemptedValueIsInvalidAccessor(
                                value ?? string.Empty
                            )
                        );
                        return Task.CompletedTask;
                    }
                    first ??= parsed;
                }

                bindingContext.Result = ModelBindingResult.Success(first);
                return Task.CompletedTask;
            }
        }
    }
}

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using EasyTrade.BrokerService.ExceptionHandling.Exceptions;
using EasyTrade.BrokerService.Helpers.FeatureFlags;
using Grpc.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace EasyTrade.BrokerService.ExceptionHandling;

public class BrokerExceptionFilter(ILogger<BrokerExceptionFilter> logger) : IExceptionFilter
{
    // Public message of a database failure on a Portfolio Insights endpoint. DbException text
    // names the db-adapter call site and carries the gRPC transport error, whose detail is the
    // database driver's own diagnostic: on these endpoints neither the response body nor the
    // handled-exception log line carries it (see DescribeForLog).
    private const string DatabaseUnavailableMessage = "Database is unavailable";

    // Public message of an unmapped exception on a Portfolio Insights endpoint. Its message and
    // stack can name internal state, so these endpoints answer it with this fixed text rather
    // than leave it to the host's error handling, whose developer exception page shows both.
    private const string InternalErrorMessage = "Internal server error";

    // The most exceptions one DescribeForLog rendering walks, so a long chain stays bounded.
    private const int MaxDescribedExceptions = 16;
    private const string ChainSeparator = " ---> ";
    private const string WithheldMessage = "message withheld";
    private const string UnavailableMessage = "message unavailable";

    // The fixed prefix GrpcHelper puts before the wrapped error's message. Only an identifier
    // passes as the operation, so text an upstream error carries can never be logged as one.
    // The non-backtracking engine matches in linear time and never times out.
    private static readonly Regex DbAdapterOperation = new(
        "^Db Adapter call error in \"(?<operation>[A-Za-z_][A-Za-z0-9_]*)\" method: ",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.NonBacktracking,
        Regex.InfiniteMatchTimeout
    );

    private readonly ILogger _logger = logger;

    public void OnException(ExceptionContext context) =>
        UpdateContext(context, GetStatusCode(context.Exception));

    /// <summary>
    /// Renders <paramref name="exception"/> for one log line, deterministically and without a
    /// stack trace; it never throws. The exception and its inner exceptions, every entry of an
    /// <see cref="AggregateException"/> included, are rendered depth first as
    /// <c>Type: detail</c> segments joined by <c> ---&gt; </c>, with short type names. Each
    /// exception appears once and at most sixteen appear; <c> ---&gt; ...</c> marks the rest.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The detail depends on the exception's type alone, so no upstream text reaches the log:
    /// a dependency failure renders only bounded fields, and the only message ever rendered is
    /// that of a broker domain exception, which is the public message the filter answers with.
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// A <see cref="DbException"/> renders as
    /// <c>DbException: db-adapter call [operation] failed with status [code]</c>. The operation
    /// is the identifier named by the fixed message prefix of <c>GrpcHelper</c>, and is left
    /// out when the message does not start with that prefix. The status is that of the first
    /// <see cref="RpcException"/> among its inner exceptions; without one,
    /// <c>with cause [type]</c> names its inner exception's type, and without an inner
    /// exception nothing follows <c>failed</c>. Its inner exceptions are not rendered again.
    /// </description></item>
    /// <item><description>
    /// An <see cref="RpcException"/> renders as <c>RpcException: status [code]</c>.
    /// </description></item>
    /// <item><description>
    /// An <see cref="HttpRequestException"/> renders as
    /// <c>HttpRequestException: request error [error]</c>, naming its
    /// <see cref="HttpRequestException.HttpRequestError"/>, followed by
    /// <c> status [code]</c>, the numeric HTTP status, when it carries one.
    /// </description></item>
    /// <item><description>
    /// A domain exception the filter answers with 400, 404 or 503, other than a
    /// <see cref="DbException"/>, renders as <c>Type: message</c>. Each run of control
    /// characters and line or paragraph separators becomes one space, so the record stays on
    /// one line, and a message that cannot be read renders as <c>message unavailable</c>.
    /// </description></item>
    /// <item><description>
    /// Any other exception renders as <c>Type: message withheld</c>, because its message can
    /// carry a transport, parser or driver diagnostic, such as an internal host name.
    /// </description></item>
    /// </list>
    /// <para>
    /// A chain holding a <see cref="DbException"/> or an <see cref="RpcException"/> is a
    /// db-adapter failure. Their messages carry driver and RPC diagnostics, such as a database
    /// login or endpoint, and an outer message can repeat an inner one, as an
    /// <see cref="AggregateException"/>'s does, so a domain exception in such a chain renders
    /// as <c>Type: message withheld</c> too. So does one in a chain longer than sixteen
    /// exceptions, because the exceptions past the bound are never classified and a rendered
    /// message could repeat one of theirs. The bounded fields above are rendered in every
    /// chain. A null exception renders as an empty string.
    /// </para>
    /// </remarks>
    public static string DescribeForLog(Exception? exception) => Describe(exception, true);

    private static int GetStatusCode(Exception exception) =>
        exception switch
        {
            BalanceNotFoundException
            or InstrumentNotFoundException
            or ProductNotFoundException
            or PriceNotFoundException
            or AlertNotFoundException => StatusCodes.Status404NotFound,
            NotEnoughMoneyException
            or NotEnoughAssetsException
            or NegativeAmountException
            or InvalidAlertException => StatusCodes.Status400BadRequest,
            DbException or PricingUnavailableException => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status500InternalServerError,
        };

    private void UpdateContext(ExceptionContext context, int statusCode)
    {
        var typeName = context.Exception.GetType().ToString();
        bool portfolioInsightsEndpoint = IsPortfolioInsightsEndpoint(context);
        // A Portfolio Insights endpoint logs the safe rendering, because a db-adapter failure's
        // message carries driver and RPC diagnostics. The type stays in its own field, so the
        // rendering drops its outermost label. Every other endpoint logs the raw message.
        string message = portfolioInsightsEndpoint
            ? Describe(context.Exception, false)
            : context.Exception.Message;

        // Any other endpoint leaves an unmapped exception unhandled, to the host's error handling.
        if ((statusCode == StatusCodes.Status500InternalServerError) && !portfolioInsightsEndpoint)
        {
            _logger.LogError("Exception not handled: ({type}: {message})", typeName, message);
            return;
        }

        ErrorResponse response = new(
            statusCode,
            GetPublicMessage(context.Exception, statusCode, portfolioInsightsEndpoint)
        );
        context.Result = new ObjectResult(response) { StatusCode = statusCode };
        context.ExceptionHandled = true;

        // A Portfolio Insights endpoint answers an unmapped exception here, with the fixed
        // InternalErrorMessage, and logs it as an error.
        if (statusCode == StatusCodes.Status500InternalServerError)
        {
            if (_logger.IsEnabled(LogLevel.Error))
            {
                _logger.LogError(
                    "Exception handled with status [{status}]: ({type}: {message})",
                    statusCode,
                    typeName.Split('.').Last(),
                    message
                );
            }
            return;
        }

        _logger.LogInformation(
            "Exception handled with status [{status}]: ({type}: {message})",
            statusCode,
            typeName.Split('.').Last(),
            message
        );
    }

    // On a Portfolio Insights endpoint a DbException answers with DatabaseUnavailableMessage, and
    // an unmapped exception, answered with status 500, with InternalErrorMessage. Every other
    // exception there, and every exception another endpoint answers, keeps its own message.
    private static string GetPublicMessage(
        Exception exception,
        int statusCode,
        bool portfolioInsightsEndpoint
    )
    {
        if (portfolioInsightsEndpoint && (exception is DbException))
        {
            return DatabaseUnavailableMessage;
        }
        if (portfolioInsightsEndpoint && (statusCode == StatusCodes.Status500InternalServerError))
        {
            return InternalErrorMessage;
        }

        return exception.Message;
    }

    // An endpoint is a Portfolio Insights endpoint when PortfolioInsightsFeatureGate is attached
    // to it through [ServiceFilter], on the action or on its controller.
    private static bool IsPortfolioInsightsEndpoint(ExceptionContext context)
    {
        return context.ActionDescriptor.FilterDescriptors.Any(descriptor =>
            descriptor.Filter is ServiceFilterAttribute serviceFilter
            && serviceFilter.ServiceType == typeof(PortfolioInsightsFeatureGate)
        );
    }

    // The rendering of DescribeForLog. Without labelOutermost the outermost segment omits its
    // "Type: " label, for a template that logs the exception type in a field of its own.
    private static string Describe(Exception? exception, bool labelOutermost)
    {
        if (exception is null)
        {
            return string.Empty;
        }

        List<Exception> chain = WalkChain(exception, true, out bool truncated);
        // A truncated walk may have stopped before a db-adapter error, and a visited message
        // such as an AggregateException's can repeat it, so an unclassified chain is unsafe.
        bool withholdMessages = truncated || chain.Exists(IsDbAdapterError);
        StringBuilder text = new();
        for (int index = 0; index < chain.Count; index++)
        {
            if (index > 0)
            {
                text.Append(ChainSeparator);
            }
            if ((index > 0) || labelOutermost)
            {
                AppendSingleLine(text, chain[index].GetType().Name);
                text.Append(": ");
            }
            AppendDetail(text, chain[index], withholdMessages);
        }
        if (truncated)
        {
            text.Append(ChainSeparator).Append("...");
        }
        return text.ToString();
    }

    // Depth first, each exception before its inner ones and an aggregate's entries in order;
    // every exception once, compared by reference, and at most MaxDescribedExceptions of them.
    // With stopAtDbException a DbException's inner exceptions are not walked, because its own
    // rendering summarises them.
    private static List<Exception> WalkChain(
        Exception root,
        bool stopAtDbException,
        out bool truncated
    )
    {
        List<Exception> chain = [];
        HashSet<Exception> seen = new(ReferenceEqualityComparer.Instance);
        Stack<Exception> pending = new();
        pending.Push(root);
        while (pending.Count > 0)
        {
            Exception current = pending.Pop();
            if (!seen.Add(current))
            {
                continue;
            }
            if (chain.Count == MaxDescribedExceptions)
            {
                truncated = true;
                return chain;
            }

            chain.Add(current);
            if (stopAtDbException && (current is DbException))
            {
                continue;
            }
            if (current is AggregateException aggregate)
            {
                for (int index = aggregate.InnerExceptions.Count - 1; index >= 0; index--)
                {
                    pending.Push(aggregate.InnerExceptions[index]);
                }
            }
            else if (current.InnerException is Exception inner)
            {
                pending.Push(inner);
            }
        }

        truncated = false;
        return chain;
    }

    private static bool IsDbAdapterError(Exception exception) =>
        exception is DbException or RpcException;

    private static void AppendDetail(StringBuilder text, Exception exception, bool withholdMessages)
    {
        if (exception is DbException dbException)
        {
            AppendDbExceptionDetail(text, dbException);
        }
        else if (exception is RpcException rpcException)
        {
            text.Append("status [").Append(rpcException.StatusCode.ToString()).Append(']');
        }
        else if (exception is HttpRequestException httpException)
        {
            AppendHttpRequestDetail(text, httpException);
        }
        else if (withholdMessages || !IsMappedException(exception))
        {
            text.Append(WithheldMessage);
        }
        else
        {
            AppendSingleLine(text, ReadMessage(exception));
        }
    }

    // Whether the filter answers the exception with 400, 404 or 503. Each such exception that
    // reaches this check is a domain exception, whose message is the public message of that
    // answer; DbException, which also answers 503, is rendered before it.
    private static bool IsMappedException(Exception exception) =>
        GetStatusCode(exception) != StatusCodes.Status500InternalServerError;

    // Its message can name the requested host and port, so only the error category and the
    // response status are rendered; both are enum values, never upstream text.
    private static void AppendHttpRequestDetail(StringBuilder text, HttpRequestException exception)
    {
        text.Append("request error [").Append(exception.HttpRequestError.ToString()).Append(']');
        if (exception.StatusCode is HttpStatusCode statusCode)
        {
            text.Append(" status [")
                .Append(((int)statusCode).ToString(CultureInfo.InvariantCulture))
                .Append(']');
        }
    }

    private static void AppendDbExceptionDetail(StringBuilder text, DbException exception)
    {
        text.Append("db-adapter call");
        Match operation = DbAdapterOperation.Match(ReadMessage(exception));
        if (operation.Success)
        {
            text.Append(" [").Append(operation.Groups["operation"].Value).Append(']');
        }
        text.Append(" failed");

        if (exception.InnerException is not Exception inner)
        {
            return;
        }
        RpcException? rpcException = WalkChain(inner, false, out _)
            .OfType<RpcException>()
            .FirstOrDefault();
        if (rpcException is not null)
        {
            text.Append(" with status [").Append(rpcException.StatusCode.ToString()).Append(']');
        }
        else
        {
            text.Append(" with cause [");
            AppendSingleLine(text, inner.GetType().Name);
            text.Append(']');
        }
    }

    // Message is virtual, so an exception type can throw from it or return null.
    private static string ReadMessage(Exception exception)
    {
        try
        {
            return exception.Message ?? string.Empty;
        }
        catch (Exception)
        {
            return UnavailableMessage;
        }
    }

    // Each run of control characters and line or paragraph separators becomes one space.
    private static void AppendSingleLine(StringBuilder text, string value)
    {
        bool inBreak = false;
        foreach (char character in value)
        {
            bool isBreak =
                char.IsControl(character)
                || (
                    char.GetUnicodeCategory(character)
                    is UnicodeCategory.LineSeparator
                        or UnicodeCategory.ParagraphSeparator
                );
            if (!isBreak)
            {
                text.Append(character);
            }
            else if (!inBreak)
            {
                text.Append(' ');
            }
            inBreak = isBreak;
        }
    }
}

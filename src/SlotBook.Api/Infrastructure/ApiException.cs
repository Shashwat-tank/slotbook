using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace SlotBook.Api.Infrastructure;

/// <summary>An expected failure that maps straight to an RFC 9457 problem response.</summary>
public class ApiException(int status, string title, string? detail = null) : Exception(detail ?? title)
{
    public int Status { get; } = status;
    public string Title { get; } = title;
    public string? Detail { get; } = detail;

    public static ApiException NotFound(string what) => new(StatusCodes.Status404NotFound, $"{what} not found");
    public static ApiException Conflict(string title, string? detail = null) => new(StatusCodes.Status409Conflict, title, detail);
    public static ApiException BadRequest(string title, string? detail = null) => new(StatusCodes.Status400BadRequest, title, detail);
    public static ApiException Forbidden(string detail) => new(StatusCodes.Status403Forbidden, "Forbidden", detail);
}

public sealed class ApiExceptionHandler(IProblemDetailsService problems) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken ct)
    {
        if (exception is not ApiException api) return false;
        http.Response.StatusCode = api.Status;
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails = new ProblemDetails { Status = api.Status, Title = api.Title, Detail = api.Detail },
        });
    }
}

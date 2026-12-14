using System.Net;

namespace Verso.Core;

// All books in one window share the budget, including preparation and targeted repairs.
public sealed class RequestWindow
{
    private readonly object gate = new();
    private int active, successes, width = 3;
    private TaskCompletionSource wake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<T> SendAsync<T>(Func<CancellationToken, Task<T>> send, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task changed;
            lock (gate)
            {
                if (active < width) { active++; break; }
                changed = wake.Task;
            }
            await changed.WaitAsync(token).ConfigureAwait(false);
        }
        var success = false;
        var reduce = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var result = await send(token).ConfigureAwait(false);
            success = true;
            return result;
        }
        catch (Exception e)
        {
            reduce = !token.IsCancellationRequested && (Transient(e) ||
                e is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests });
            throw;
        }
        finally
        {
            lock (gate)
            {
                active--;
                if (reduce) { width = Math.Max(1, width / 2); successes = 0; }
                else if (success && width < 5 && ++successes >= width) { width++; successes = 0; }
                var previous = wake;
                wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                previous.TrySetResult();
            }
        }
    }

    public static bool Transient(Exception error) => error is HttpIOException or
        HttpRequestException { StatusCode: null or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout };
}

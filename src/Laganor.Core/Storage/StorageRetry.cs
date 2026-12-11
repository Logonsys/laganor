using System.Runtime.ExceptionServices;

namespace Laganor.Core.Storage;

public sealed record StorageRetryAttempt(int Attempt, StorageException Error, TimeSpan Delay);

public static class StorageRetry
{
    public static async Task<T> ExecuteAsync<T>(
        Func<int, CancellationToken, Task<T>> operation,
        StorageRetryOptions options,
        TimeProvider time,
        Func<double> jitter,
        Action<StorageRetryAttempt>? onRetry,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(jitter);

        var maxAttempts = Math.Clamp(options.MaxAttempts, 1, StorageRetryOptions.MaxAttemptsLimit);
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await operation(attempt, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var failure = StorageException.Classify(ex);
                if (!failure.IsTransient || attempt >= maxAttempts)
                {
                    ExceptionDispatchInfo.Capture(ex).Throw();
                }

                var delay = options.DelayBefore(attempt + 1, jitter());
                onRetry?.Invoke(new StorageRetryAttempt(attempt, failure, delay));
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }
}

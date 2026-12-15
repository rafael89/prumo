using System.Net;

namespace Prumo.Infrastructure.Documents;

public static class DocumentDownloadRetryPolicy
{
    // The final recovery uses the same persisted attempt counter, even across restarts.
    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(6)
    ];

    public static int MaxAttempts => Delays.Length + 1;

    public static bool IsTemporaryOutage(HttpStatusCode? status) => (int?)status is 502 or 503 or 504 or 520;

    public static TimeSpan DelayAfter(int attempt) =>
        attempt >= 1 && attempt <= Delays.Length ? Delays[attempt - 1] : TimeSpan.Zero;
}

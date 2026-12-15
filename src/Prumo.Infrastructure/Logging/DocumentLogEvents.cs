using Microsoft.Extensions.Logging;

namespace Prumo.Infrastructure.Logging;

public static class DocumentLogEvents
{
    public static readonly EventId AutomaticRecovery = new(4101, nameof(AutomaticRecovery));
}

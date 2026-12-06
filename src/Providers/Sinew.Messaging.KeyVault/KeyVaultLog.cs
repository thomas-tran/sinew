using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging.KeyVault;

internal static partial class KeyVaultLog
{
    [LoggerMessage(EventId = 400, Level = LogLevel.Warning, Message = "Key Vault could not unwrap message key {KeyId}: {Cause}. Messages that need it fail or are redelivered until it can.")]
    public static partial void UnwrapFailed(ILogger logger, Exception exception, string keyId, string cause);

    [LoggerMessage(EventId = 401, Level = LogLevel.Warning, Message = "Key Vault could not wrap a new message key: {Cause}.")]
    public static partial void WrapFailed(ILogger logger, Exception exception, string cause);

    [LoggerMessage(EventId = 402, Level = LogLevel.Error, Message = "The wrapped key for message key {KeyId} in the catalog is unusable: {Problem}.")]
    public static partial void CatalogEntryUnusable(ILogger logger, string keyId, string problem);
}

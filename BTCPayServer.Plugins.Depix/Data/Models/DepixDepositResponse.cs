#nullable enable

namespace BTCPayServer.Plugins.Depix.Data.Models;

public sealed record DepixDepositResponse(string QrId, string? QrImageUrl, string QrCopyPaste);

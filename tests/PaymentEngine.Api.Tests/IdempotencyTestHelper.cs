using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PaymentEngine.Api.Tests;

internal static class IdempotencyTestHelper
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string ComputeTransferFingerprint(Guid sourceAccountId, Guid destinationAccountId, decimal amount)
    {
        return ComputeTransferFingerprint(sourceAccountId.ToString("D"), destinationAccountId.ToString("D"), amount);
    }

    public static string ComputeTransferFingerprint(string canonicalJsonBody)
    {
        using var document = JsonDocument.Parse(canonicalJsonBody);
        var root = document.RootElement;

        return ComputeTransferFingerprint(
            root.GetProperty("sourceAccountId").GetString()!,
            root.GetProperty("destinationAccountId").GetString()!,
            root.GetProperty("amount").GetDecimal());
    }

    private static string ComputeTransferFingerprint(string sourceAccountId, string destinationAccountId, decimal amount)
    {
        var canonicalPayload = JsonSerializer.Serialize(new
        {
            sourceAccountId,
            destinationAccountId,
            amount = amount.ToString("0.############################", CultureInfo.InvariantCulture)
        }, Options);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPayload)));
    }
}

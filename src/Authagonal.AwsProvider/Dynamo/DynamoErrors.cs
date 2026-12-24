using Amazon.DynamoDBv2;

namespace Authagonal.AwsProvider.Dynamo;

internal static class DynamoErrors
{
    /// <summary>
    /// DynamoDB refused a write because the item would exceed 400 KB. It has no error code of its own: it is
    /// a <c>ValidationException</c> told apart only by its message.
    /// </summary>
    public static bool IsItemTooLarge(AmazonDynamoDBException ex)
        => ex.ErrorCode == "ValidationException"
            && (ex.Message.StartsWith("Item size has exceeded the maximum allowed size", StringComparison.Ordinal)
                || ex.Message.StartsWith("Item size to update has exceeded the maximum allowed size", StringComparison.Ordinal));
}

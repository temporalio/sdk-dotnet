namespace Temporalio.HistorySource;

internal sealed class UnresolvedException(string message) : Exception(message);

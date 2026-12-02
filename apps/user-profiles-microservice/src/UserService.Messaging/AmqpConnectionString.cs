namespace UserService.Messaging;

/// <summary>Converts the EasyNetQ style connection string used in this repo to the amqp URI Rebus expects.</summary>
public static class AmqpConnectionString
{
    public static string From(string easyNetQConnectionString)
    {
        ArgumentNullException.ThrowIfNull(easyNetQConnectionString);

        var parts = easyNetQConnectionString
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .ToDictionary(pair => pair[0].ToLowerInvariant(), pair => pair[1]);

        var host = parts.GetValueOrDefault("host", "localhost");
        var port = parts.GetValueOrDefault("port", "5672");
        var user = Uri.EscapeDataString(parts.GetValueOrDefault("username", "guest"));
        var password = Uri.EscapeDataString(parts.GetValueOrDefault("password", "guest"));
        var vhost = parts.GetValueOrDefault("virtualhost", string.Empty);

        return $"amqp://{user}:{password}@{host}:{port}/{Uri.EscapeDataString(vhost)}";
    }
}

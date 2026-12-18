namespace Accordry.Api.Authentication;

internal static class RedisScripts
{
    public static string RateLimit { get; } = Load(nameof(RateLimit));
    public static string LoginAttempts { get; } = Load(nameof(LoginAttempts));
    public static string Sessions { get; } = Load(nameof(Sessions));

    private static string Load(string name)
    {
        Type type = typeof(RedisScripts);
        using Stream stream = type.Assembly.GetManifestResourceStream(type, $"Scripts.{name}.lua")
            ?? throw new InvalidOperationException($"Missing embedded Redis script {name}.lua.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

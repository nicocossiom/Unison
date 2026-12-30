namespace Unison.Client;

public static class UnisonReleases
{
    public static string Page => System.Environment.GetEnvironmentVariable("UNISON_RELEASES_PAGE") ?? "Unison releases";
    public const string StudioUpdates = "";
}

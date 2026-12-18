namespace DeltaTor.App;

/// <summary>
/// Localized copy for <see cref="ChainSheet"/>'s fetch states, one language at
/// a time (<see cref="DeltaTor.Core.Config.Language"/>).
/// </summary>
public sealed record ChainStrings(
    string Fetching,
    string FetchFailed,
    string Retry)
{
    public static ChainStrings For(string? language) => language switch
    {
        DeltaTor.Core.Config.LanguageRussian => Russian,
        DeltaTor.Core.Config.LanguagePersian => Persian,
        _ => English
    };

    private static readonly ChainStrings English = new(
        Fetching: "Fetching servers\u2026",
        FetchFailed: "Could not fetch the server list",
        Retry: "RETRY");

    private static readonly ChainStrings Russian = new(
        Fetching: "Получение серверов\u2026",
        FetchFailed: "Не удалось получить список серверов",
        Retry: "ПОВТОРИТЬ");

    private static readonly ChainStrings Persian = new(
        Fetching: "در حال دریافت سرورها\u2026",
        FetchFailed: "دریافت لیست سرورها ناموفق بود",
        Retry: "تلاش دوباره");
}

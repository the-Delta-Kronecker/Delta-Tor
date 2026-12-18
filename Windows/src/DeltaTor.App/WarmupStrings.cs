namespace DeltaTor.App;

/// <summary>
/// Localized copy for <see cref="WarmupDialog"/>, one language at a time
/// (<see cref="DeltaTor.Core.Config.Language"/>).
///
/// The dialog is the first thing a new user reads, so it says three things in
/// order: that the check makes the first real connect faster, that this is why
/// it is worth waiting now, and that the whole thing takes about a minute.
/// <see cref="Attempt"/> carries `{round}` / `{total}` markers rather than being
/// assembled by the caller, because the word order differs between the three
/// languages.
///
/// Kept in the App layer because it is presentation, alongside the dialog it
/// serves and the Android warmupStrings it mirrors (MainActivity 874).
/// </summary>
public sealed record WarmupStrings(
    string Title,
    string RunningTitle,
    string Lead,
    string Why,
    string Duration,
    string Start,
    string Attempt,
    string Starting)
{
    public static WarmupStrings For(string language) => language switch
    {
        DeltaTor.Core.Config.LanguageRussian => Russian,
        DeltaTor.Core.Config.LanguagePersian => Persian,
        _ => English
    };

    private static readonly WarmupStrings English = new(
        Title: "FIRST-RUN NETWORK CHECK",
        RunningTitle: "CHECKING YOUR NETWORK",
        Lead: "DeltaTor checks which connections work on your network, so your first real connect is faster.",
        Why: "This runs once, on first launch. It will not connect you \u2014 you start the connection yourself when it is done.",
        Duration: "The whole check takes about a minute. Please be patient.",
        Start: "START",
        Attempt: "Attempt {round} of {total}",
        Starting: "Starting\u2026");

    private static readonly WarmupStrings Russian = new(
        Title: "ПРОВЕРКА СЕТИ",
        RunningTitle: "ПРОВЕРКА СЕТИ",
        Lead: "DeltaTor проверит, какие подключения работают в вашей сети, чтобы потом подключаться быстрее.",
        Why: "Это делается только один раз, при первом запуске. Приложение не будет вас подключать — после проверки вы подключитесь сами.",
        Duration: "Вся проверка занимает около минуты. Пожалуйста, подождите.",
        Start: "НАЧАТЬ",
        Attempt: "Попытка {round} из {total}",
        Starting: "Запуск\u2026");

    private static readonly WarmupStrings Persian = new(
        Title: "تست اولیه شبکه",
        RunningTitle: "تست شبکه",
        Lead: "دلتا تور بررسی می‌کند کدام اتصال‌ها روی شبکهٔ شما کار می‌کنند تا اتصال‌های بعدی سریع‌تر برقرار شوند.",
        Why: "این تست فقط یک بار و در اولین اجرا انجام می‌شود. برنامه شما را متصل نمی‌کند؛ پس از پایان تست، خودتان اتصال را اجرا می‌کنید.",
        Duration: "کل تست حدود یک دقیقه طول می‌کشد، لطفاً صبور باشید.",
        Start: "شروع",
        Attempt: "تلاش {round} از {total}",
        Starting: "شروع\u2026");
}

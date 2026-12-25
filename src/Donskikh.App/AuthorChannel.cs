using Donskikh.Core;

namespace Donskikh.App;

/// <summary>Канал автора и поддержка проекта — те же ссылки, что в Mac-версии (<c>AuthorChannel</c>, 1.1.9).</summary>
public static class AuthorChannel
{
    public const string Url = "https://t.me/donskikh_music";
    public const string DonationUrl = "https://www.donationalerts.com/r/donskikhserg";
    /// <summary>Подписка VK Donut — «Стать доном».</summary>
    public const string DonutUrl = "https://vk.com/kvn.online?w=donut_payment-13441231&levelId=825";

    /// <summary>Окно благодарности — один раз, на третьем запуске.</summary>
    public const int PromptLaunch = 3;

    public static bool ShouldPrompt(int launchCount, bool alreadyShown) => !alreadyShown && launchCount >= PromptLaunch;
}

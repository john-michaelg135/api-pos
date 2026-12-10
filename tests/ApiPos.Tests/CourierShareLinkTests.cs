using Applications.CourierTracking;

namespace ApiPos.Tests;

// Issue #106: the share link of a self-booked delivery is checked for form only, and kept as pasted.
public class CourierShareLinkTests
{
    [Theory]
    [InlineData("https://share.lalamove.com/?PH1234567890&lang=en_PH&sign=abc%2Fdef&source=api_wrapper")]
    [InlineData("  https://web.lalamove.com/share/abc#driver  ")]
    [InlineData("https://share.lalamove.com/?stops=1|2&sign={abc}")] // refused before #106 by Uri.IsWellFormedUriString
    public void Accepts_https_share_links_and_keeps_their_path_and_query(string raw)
    {
        var (link, error) = CourierShareLink.Validate(raw);
        Assert.Null(error);
        Assert.Equal(raw.Trim(), link);
    }

    [Theory]
    [InlineData(null, "Paste the share link")]
    [InlineData("   ", "Paste the share link")]
    [InlineData("share.lalamove.com/?abc", "starting with https://")]
    [InlineData("107900701184", "starting with https://")]
    [InlineData("ftp://share.lalamove.com/abc", "starting with https://")]
    [InlineData("http://share.lalamove.com/?abc", "http:// aren't accepted")]
    [InlineData("https://share.lalamove.com/?a b", "spaces or line breaks")]
    [InlineData("https://share.lalamove.com/?a\nb", "spaces or line breaks")]
    [InlineData("https://staff:secret@share.lalamove.com/?abc", "username or password")]
    [InlineData("https://localhost/abc", "full web address")]
    public void Refuses_with_a_reason_staff_can_act_on(string? raw, string reason)
    {
        var (link, error) = CourierShareLink.Validate(raw);
        Assert.Null(link);
        Assert.Contains(reason, error);
    }

    [Fact]
    public void Keeps_the_500_character_limit()
    {
        var prefix = "https://share.lalamove.com/?";
        Assert.Null(CourierShareLink.Validate(prefix + new string('a', 500 - prefix.Length)).Error);
        Assert.Contains("500 characters", CourierShareLink.Validate(prefix + new string('a', 501 - prefix.Length)).Error);
    }
}

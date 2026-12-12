using System.Text.Json;

namespace MddBooster.Tests.Cli;

/// <summary>
/// <c>mdd</c> 는 전역 도구라 설치된 머신의 런타임에서 돈다 — 대상 판(10)보다 새 런타임만 있는
/// 곳(SDK 11 이미지)에서도 떠야 한다. 기본 롤포워드는 같은 큰 판 안에서만 움직이므로
/// <c>rollForward: Major</c> 가 런타임 설정에 실려야 한다.
/// </summary>
public sealed class ToolRuntimeTests
{
    [Fact]
    public void Tool_runtime_config_rolls_forward_to_a_newer_major_runtime()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "mdd.runtimeconfig.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));

        var rollForward = doc.RootElement.GetProperty("runtimeOptions").GetProperty("rollForward").GetString();

        Assert.Equal("Major", rollForward);
    }
}

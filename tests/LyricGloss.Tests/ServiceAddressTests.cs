using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 省略协议时补 http 还是 https。原来按字符串开头认本机：<c>10.example.com</c> 这种公网域名会被补成 http，
/// API Key 和歌词就明文出去了。要按主机认。
/// </summary>
public class ServiceAddressTests
{
    [Theory]
    [InlineData("10.example.com/v1")]
    [InlineData("10.0.0.1.example.com")]
    [InlineData("localhost.foo.com")]
    [InlineData("localhostess.com:8080/v1")]
    [InlineData("127.evil.com")]
    [InlineData("192.168.evil.com/v1")]
    [InlineData("notlocalhost")]
    [InlineData("127.0.0.1@evil.com/v1")]
    [InlineData("api.example.com/127.0.0.1")]
    [InlineData("8.8.8.8:8080")]
    [InlineData("11.0.0.1")]
    [InlineData("172.15.0.1")]
    [InlineData("172.32.0.1/v1")]
    [InlineData("192.169.0.1")]
    [InlineData("169.253.1.1")]
    [InlineData("[2001:db8::1]:8080/v1")]
    [InlineData("[::ffff:8.8.8.8]")]
    public void 不是本机也不是局域网就补https(string text)
    {
        Assert.True(OnlineService.TryNormalizeAddress(text, out var address));
        Assert.StartsWith("https://", address);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("LocalHost:1234/v1")]
    [InlineData("api.localhost:3000")]
    [InlineData("localhost.:1234")]
    [InlineData("127.0.0.1:1234/v1")]
    [InlineData("127.9.9.9")]
    [InlineData("10.0.0.5")]
    [InlineData("192.168.1.20:8000/v1")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.1:80/v1")]
    [InlineData("169.254.3.4")]
    [InlineData("[::1]:1234/v1")]
    [InlineData("[fd12:3456::1]/v1")]
    [InlineData("[fe80::1]:8080")]
    [InlineData("[::ffff:192.168.1.2]:1234")]
    public void 真正的本机与局域网补http(string text)
    {
        Assert.True(OnlineService.TryNormalizeAddress(text, out var address));
        Assert.Equal("http://" + text, address);
    }

    [Fact]
    public void 写明了协议的照原样()
    {
        Assert.True(OnlineService.TryNormalizeAddress(" http://example.com/v1/ ", out var plain));
        Assert.Equal("http://example.com/v1", plain);
        Assert.True(OnlineService.TryNormalizeAddress("https://192.168.1.2/v1/chat/completions", out var local));
        Assert.Equal("https://192.168.1.2/v1", local);
        Assert.False(OnlineService.TryNormalizeAddress("ftp://192.168.1.2", out _));
        Assert.False(OnlineService.TryNormalizeAddress("不是 网址", out _));
    }
}

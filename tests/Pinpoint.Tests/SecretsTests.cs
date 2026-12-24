using Pinpoint.Runtime;
using Xunit;

namespace Pinpoint.Tests;

public sealed class SecretsTests
{
    const string Jwt = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiIxIn0.c2ln-bmF0_dXJl";

    [Theory]
    // Connection strings, as they are and inside described and escaped values.
    [InlineData("Server=db;User ID=sa;Password=hunter2;Encrypt=true", "Server=db;User ID=sa;Password=<masked>;Encrypt=true")]
    [InlineData("Server=db;pwd = a,b\"c d ;Encrypt=true", "Server=db;pwd = <masked>;Encrypt=true")]
    [InlineData("Server=db;Password='a;b''c';Encrypt=true", "Server=db;Password=<masked>;Encrypt=true")]
    [InlineData("[\"Server=db;Password=hunter2\", 5]", "[\"Server=db;Password=<masked>\", 5]")]
    [InlineData("[\"Password=\\\"a;b\\\";Server=db\", 5]", "[\"Password=<masked>;Server=db\", 5]")]
    [InlineData("\"Server=db;Password=hunt…\"", "\"Server=db;Password=<masked>\"")]
    [InlineData("\"{\\\"db\\\":\\\"Server=db;Password=hunter2\\\",\\\"port\\\":1}\"", "\"{\\\"db\\\":\\\"Server=db;Password=<masked>\\\",\\\"port\\\":1}\"")]
    [InlineData("redis:6379,password=hunter2,abortConnect=False", "redis:6379,password=<masked>,abortConnect=False")]
    [InlineData("AccountName=a;AccountKey=ab+/12==;EndpointSuffix=x", "AccountName=a;AccountKey=<masked>;EndpointSuffix=x")]
    [InlineData("mongodb+srv://bob:hunter2@host/db", "mongodb+srv://bob:<masked>@host/db")]
    // Tokens.
    [InlineData($"[\"{Jwt}\", 1]", "[\"<masked>\", 1]")]
    [InlineData("\"eyJhbGciOiJSUzI1…\"", "\"<masked>\"")]
    [InlineData("\"Bearer abc123def456\"", "\"Bearer <masked>\"")]
    [InlineData("/file?token=abc&page=2", "/file?token=<masked>&page=2")]
    [InlineData("grant_type=password&password=p%40ss&client_secret=xyz&scope=api", "grant_type=password&password=<masked>&client_secret=<masked>&scope=api")]
    // Values under a telling name.
    [InlineData("{\"access_token\":\"opaque\",\"expires_in\":5}", "{\"access_token\":\"<masked>\",\"expires_in\":5}")]
    [InlineData("Login{User:\"bob\", Password:\"a\\\"b\", Remember:true}", "Login{User:\"bob\", Password:\"<masked>\", Remember:true}")]
    [InlineData("Map(1){\"ApiKey\" => \"k\"}", "Map(1){\"ApiKey\" => \"<masked>\"}")]
    [InlineData("{\"password\":\"cut off he…", "{\"password\":\"<masked>")]
    [InlineData("UPDATE u SET x = 1\n-- @Password = hunter2\n-- @Id = 5", "UPDATE u SET x = 1\n-- @Password = <masked>\n-- @Id = 5")]
    public void CredentialsAreHidden(string text, string expected)
    {
        Assert.Equal(expected, Secrets.Hide(text));
        Assert.Equal(expected, Secrets.Hide(expected));
    }

    [Theory]
    [InlineData("SELECT [Password] FROM u WHERE Password = @p1 AND [Token] = @p2")]
    [InlineData("User{Password:null, HasPassword:true, Token:\"\"}")]
    [InlineData("CancellationToken{…}, the password is required, Bearer authentication")]
    [InlineData("Server=db;Integrated Security=true;SharedAccessKeyName=Root")]
    [InlineData("https://host:8080/a@b?tokens=5")]
    [InlineData("System.Text.Json, Version=8.0.0.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51")]
    public void OtherTextIsLeftAlone(string text) => Assert.Equal(text, Secrets.Hide(text));

    [Fact]
    public void LargeValuesAreCheckedInTime()
    {
        foreach (var filler in new[] { "a", "eyJ", "\\", "password=", "bearer ", "://", "\"token\":\"", "password=\\\"", "a,", "a b, " })
        {
            var text = string.Concat(Enumerable.Repeat(filler, 64 * 1024 / filler.Length));
            Assert.DoesNotContain("not checked", Secrets.Hide(text), StringComparison.Ordinal);
            Assert.DoesNotContain("not checked", Secrets.Hide($"password={text}"), StringComparison.Ordinal);
            Assert.DoesNotContain("not checked", Secrets.Hide($"\"password\":\"{text}"), StringComparison.Ordinal);
        }
    }
}

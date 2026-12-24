using System.Text;
using System.Text.Json;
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

    /// <summary>What an app sends when it logs its settings: nothing about it says which of them are secret.</summary>
    [Theory]
    [InlineData("[Mail:Password, Tr0ub4dor&3xyz]", "[Mail:Password, <masked>]")]
    [InlineData("it is Tr0ub4dor\\u00263xyz", "it is <masked>\\u00263xyz")]
    [InlineData("[Auth:Key, \"quo\"ted\\value9]", "[Auth:Key, <masked>]")]
    [InlineData("[Signing:PrivateKey, -----BEGIN KEY-----\nMIIEvQIBADANBgkqhkiG9w0B…", "[Signing:PrivateKey, -----BEGIN KEY-----\n<masked>…")]
    [InlineData("Central, Server=db;Uid=sa;Extra=s3cr3t-central", "Central, Server=db;Uid=sa;Extra=<masked>")]
    [InlineData("the correcthorsebatterystaple of [Mail:User, administrator] at 1234567890", "the <masked> of [Mail:User, administrator] at 1234567890")]
    public void TheSecretsAProcessWasGivenAreHiddenEverywhere(string text, string expected)
    {
        var secrets = KnownSecrets.In(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Mail:Password"] = "Tr0ub4dor&3xyz",
            ["Auth:Key"] = "\"quo\"ted\\value9",
            ["Signing:PrivateKey"] = "-----BEGIN KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASC\n-----END KEY-----",
            ["ConnectionStrings:Central"] = "Server=db;User ID=sa;Password=s3cr3t-central;Encrypt=true",
            ["RECOVERY_PASSPHRASE"] = "correcthorsebatterystaple",
            ["Mail:User"] = "administrator",
            // Too much like other text to look for, or not secrets.
            ["PIN_TOKEN"] = "1234567890",
            ["Mail:PasswordFile"] = "/run/secrets/mail-password",
            ["Short:Secret"] = "abc",
        });
        var to = new Utf8Text();
        to.Quote("before Tr0ub4dor&3xyz");
        var from = to.Length;
        to.Quote(text).Mask(from, secrets);
        Assert.Equal("before Tr0ub4dor&3xyz" + expected, string.Concat(Encoding.UTF8.GetString(to.Written).Split("\"\"").Select(part => JsonSerializer.Deserialize<string>($"\"{part.Trim('"')}\""))));
    }

    /// <summary>Secrets made of whatever escaping makes difficult, next to each other: the line stays JSON and they are gone from it.</summary>
    [Fact]
    public void MaskingKeepsALineValid()
    {
        const string letters = "nut\"\\\n&é0a/+";
        var state = 1u;
        int Next(int below)
        {
            state = state * 1664525 + 1013904223;
            return (int)(state >> 8) % below;
        }

        string Text(int length) => string.Concat(Enumerable.Range(0, length).Select(_ => letters[Next(letters.Length)]));
        for (var i = 0; i < 3000; i++)
        {
            var secret = Text(8 + Next(32)) + "Zz9";
            var secrets = KnownSecrets.In([KeyValuePair.Create("Fuzz:Password", (string?)secret)]);
            var said = Text(Next(12)) + secret + Text(Next(12));
            var masked = JsonSerializer.Deserialize<string>(new Utf8Text().Quote(said).Mask(0, secrets).Written)!;
            var twice = JsonSerializer.Deserialize<string>(new Utf8Text().Quote(JsonSerializer.Serialize(said, Plain)).Mask(0, secrets).Written)!;
            if (secret.Contains('\n', StringComparison.Ordinal)) continue;
            Assert.DoesNotContain(secret, masked, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, JsonSerializer.Deserialize<string>(twice)!, StringComparison.Ordinal);
        }
    }

    static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}

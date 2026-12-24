using System.Data.Common;
using System.Text;

namespace Pinpoint.Fixtures;

/// <summary>Code that asks something of a server or a database.</summary>
static class Remote
{
    public static async Task<string> Ask(HttpClient http, string path)
    {
        using var body = new StringContent("{\"question\":\"why\",\"password\":\"hunter2\"}", Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(new Uri(path, UriKind.Relative), body).ConfigureAwait(false);
        return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}";
    }

    public static async Task<string> Query(DbConnection connection)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = "SELECT @a + 1";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@a";
            parameter.Value = 41;
            command.Parameters.Add(parameter);
            var found = await command.ExecuteScalarAsync().ConfigureAwait(false);
            command.CommandText = "SELECT nothing";
            try
            {
                return $"{found} {await command.ExecuteNonQueryAsync().ConfigureAwait(false)}";
            }
            catch (DbException error)
            {
                return $"{found} {error.Message}";
            }
        }
    }

    public static void Run(Action send) => send();
}

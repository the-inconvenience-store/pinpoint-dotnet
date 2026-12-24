using StackExchange.Redis;

namespace Pinpoint.Fixtures;

/// <summary>Redis commands, called in the ways the compiler has different code for.</summary>
static class RedisStore
{
    static readonly LuaScript Script = LuaScript.Prepare("return redis.call('GET', @key)");

    public static async Task<string> Run(IDatabase db)
    {
        var set = await db.StringSetAsync("greeting", "hello", TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        var sync = Read(db);
        var missing = await db.StringGetAsync("missing").ConfigureAwait(false);
        var many = await db.StringGetAsync(["greeting", "missing"]).ConfigureAwait(false);
        var raw = (byte[]?)await db.StringGetAsync("binary").ConfigureAwait(false);
        var scripted = await db.ScriptEvaluateAsync(Script, new { key = (RedisKey)"greeting" }).ConfigureAwait(false);
        var batch = db.CreateBatch();
        var batched = batch.StringGetAsync("greeting");
        batch.Execute();
        return $"{set} {sync} {missing.IsNull} {many.Length} {raw?.Length} {scripted} {await batched.ConfigureAwait(false)}";
    }

    static RedisValue Read(IDatabase db) => db.StringGet("greeting");

    public static string Fail(IDatabase db)
    {
        try
        {
            return db.HashGet("greeting", "field").ToString();
        }
        catch (RedisServerException error) when (error.Message.StartsWith("WRONGTYPE", StringComparison.Ordinal))
        {
            return error.Message;
        }
    }

    public static async Task<string> FailLater(IDatabase db)
    {
        try
        {
            return (await db.HashGetAsync("greeting", "field").ConfigureAwait(false)).ToString();
        }
        catch (RedisServerException error)
        {
            return error.Message;
        }
    }
}

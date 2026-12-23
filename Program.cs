using System.ClientModel;
using System.ClientModel.Primitives;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using OpenAI;
using Sentry;
using Sentry.Extensions.AI;

string version = args.Length > 0 ? args[0].ToLowerInvariant() : "before";
int runsPerQuestion = args.Length > 1 ? int.Parse(args[1]) : 1;
string? onlyQuestion = args.Length > 2 ? args[2].ToUpperInvariant() : null;

if (version is not ("before" or "after"))
{
    Console.WriteLine("Usage: dotnet run -- before|after [runs per question] [question id, for example Q1]");
    return;
}

var config = new ConfigurationBuilder()
    .AddUserSecrets<Program>()
    .Build();

string llmKey = config["Llm:ApiKey"]!;
string llmModel = config["Llm:Model"]!;
string llmEndpoint = config["Llm:Endpoint"]!;
string sentryDsn = config["Sentry:Dsn"]!;
string connectionString = config["Sql:ReadOnly"]!;

using var sentry = SentrySdk.Init(options =>
{
    options.Dsn = sentryDsn;
    options.TracesSampleRate = 1.0;
    options.Debug = false;
    options.Environment = "development";
});

var openAi = new OpenAIClient(
    new ApiKeyCredential(llmKey),
    new OpenAIClientOptions
    {
        Endpoint = new Uri(llmEndpoint),
        NetworkTimeout = TimeSpan.FromSeconds(60),
        RetryPolicy = new ClientRetryPolicy(maxRetries: 1)
    });

IChatClient sentryClient = openAi.GetChatClient(llmModel)
    .AsIChatClient()
    .AddSentry(options => options.Experimental.AgentName = "SqlAgent");

IChatClient chatClient = new ChatClientBuilder(sentryClient)
    .UseFunctionInvocation()
    .Build();

int toolCalls = 0;

AIFunction[] tools = version == "before"
    ? new[]
    {
        // Before: one tool that returns every matching row
        AIFunctionFactory.Create(
            SearchCustomersAllRowsAsync,
            "search_customers",
            "Searches customers. All filters are optional. Returns every matching customer.")
    }
    : new[]
    {
        // After: the database counts, and lists are capped at 10 rows        
        AIFunctionFactory.Create(
            CountCustomersAsync,
            "count_customers",
            "Counts customers that match the filters. All filters are optional. Use this for any 'how many' question."),
        AIFunctionFactory.Create(
            SearchCustomersLimitedAsync,
            "search_customers",
            "Searches customers. All filters are optional. Returns the total number of matches and at most 10 example customers.")
    };

var chatOptions = new ChatOptions
{
    ModelId = llmModel,
    Tools = [.. tools]
}.AddSentryToolInstrumentation();

var questions = new (string Id, string Text)[]
{
    ("Q1", "How many customers live in Dubai?"),
    ("Q2", "How many inactive customers live in London?"),
    ("Q3", "How many customers are named Sara Khan?"),
    ("Q4", "How many customers named Zainab Khan live in Lahore?"),
    ("Q5", "Which city does the customer with the email omar.malik4@company.example live in?")
};

if (onlyQuestion is not null)
{
    questions = questions.Where(q => q.Id == onlyQuestion).ToArray();
}

string resultsFile = onlyQuestion is null ? "results.csv" : "results-demo.csv";
if (!File.Exists(resultsFile))
{
    File.WriteAllText(resultsFile,
        "Version,Question,Run,Status,InputTokens,OutputTokens,TotalTokens,Seconds,ToolCalls,Answer\n");
}

int totalRuns = questions.Length * runsPerQuestion;
int runIndex = 0;

foreach (var (id, text) in questions)
{
    for (int run = 1; run <= runsPerQuestion; run++)
    {
        runIndex++;
        toolCalls = 0;

        var transaction = SentrySdk.StartTransaction($"sql-agent-{version}", "gen_ai.invoke_agent");
        transaction.SetTag("version", version);
        transaction.SetTag("question", id);
        transaction.SetTag("run", run.ToString());
        SentrySdk.ConfigureScope(scope => scope.Transaction = transaction);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "You answer questions about customers by using the tools. Reply with one short sentence."),
            new(ChatRole.User, text)
        };

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var stopwatch = Stopwatch.StartNew();

        string status = "ok";
        string answer = "";
        long inputTokens = 0, outputTokens = 0, totalTokens = 0;
        Exception? error = null;

        try
        {
            var response = await chatClient.GetResponseAsync(messages, chatOptions, timeout.Token);
            answer = response.Text;
            inputTokens = response.Usage?.InputTokenCount ?? 0;
            outputTokens = response.Usage?.OutputTokenCount ?? 0;
            totalTokens = response.Usage?.TotalTokenCount ?? 0;
        }
        catch (Exception ex)
        {
            error = ex;
            status = ex is ClientResultException clientError ? $"error {clientError.Status}" : ex.GetType().Name;
            answer = ex is ClientResultException details
                ? $"{ex.Message} {details.GetRawResponse()?.Content}"
                : ex.Message;
            SentrySdk.CaptureException(ex);
        }
        finally
        {
            stopwatch.Stop();
            if (error is null)
            {
                transaction.Finish();
            }
            else
            {
                transaction.Finish(error);
            }
        }

        double seconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 2);
        Console.WriteLine(
            $"[{runIndex}/{totalRuns}] {version} {id} run {run}: {status}, {totalTokens} tokens " +
            $"({inputTokens} in, {outputTokens} out), {seconds}s, {toolCalls} tool calls");
        Console.WriteLine($"    {answer.ReplaceLineEndings(" ")}");

        string csvAnswer = answer.ReplaceLineEndings(" ").Replace("\"", "\"\"");
        File.AppendAllText(resultsFile,
            $"{version},{id},{run},{status},{inputTokens},{outputTokens},{totalTokens},{seconds},{toolCalls},\"{csvAnswer}\"\n");

        if (runIndex < totalRuns)
        {
            await Task.Delay(TimeSpan.FromSeconds(65));
        }
    }
}

async Task<string> SearchCustomersAllRowsAsync(
    [Description("City name, for example Dubai")] string? city = null,
    [Description("Text the email contains, for example a domain or a full email address")] string? emailContains = null,
    [Description("Text the full name contains")] string? nameContains = null,
    [Description("true for active customers, false for inactive customers")] bool? isActive = null)
{
    toolCalls++;
    await using var connection = new SqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();

    string where = AddFilters(command, city, emailContains, nameContains, isActive);
    command.CommandText =
        "SELECT Id, FullName, Email, City, Country, SignupDate, IsActive, TotalOrders " +
        $"FROM dbo.AgentCustomers {where} ORDER BY Id";

    return await ReadRowsAsync(command);
}

async Task<string> CountCustomersAsync(
    [Description("City name, for example Dubai")] string? city = null,
    [Description("Text the email contains, for example a domain or a full email address")] string? emailContains = null,
    [Description("Text the full name contains")] string? nameContains = null,
    [Description("true for active customers, false for inactive customers")] bool? isActive = null)
{
    toolCalls++;
    await using var connection = new SqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();

    string where = AddFilters(command, city, emailContains, nameContains, isActive);
    command.CommandText = $"SELECT COUNT(*) FROM dbo.AgentCustomers {where}";

    int count = (int)(await command.ExecuteScalarAsync())!;
    return $"{count} customers match.";
}

async Task<string> SearchCustomersLimitedAsync(
    [Description("City name, for example Dubai")] string? city = null,
    [Description("Text the email contains, for example a domain or a full email address")] string? emailContains = null,
    [Description("Text the full name contains")] string? nameContains = null,
    [Description("true for active customers, false for inactive customers")] bool? isActive = null)
{
    toolCalls++;
    await using var connection = new SqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();

    string where = AddFilters(command, city, emailContains, nameContains, isActive);
    command.CommandText =
        $"SELECT COUNT(*) FROM dbo.AgentCustomers {where}; " +
        "SELECT TOP (10) Id, FullName, Email, City, Country, SignupDate, IsActive, TotalOrders " +
        $"FROM dbo.AgentCustomers {where} ORDER BY Id";

    await using var reader = await command.ExecuteReaderAsync();
    await reader.ReadAsync();
    int total = reader.GetInt32(0);
    await reader.NextResultAsync();

    var result = new StringBuilder($"Total matches: {total}. Showing at most 10:\n");
    result.Append(await FormatRowsAsync(reader));
    return result.ToString();
}

static string AddFilters(SqlCommand command, string? city, string? emailContains, string? nameContains, bool? isActive)
{
    var where = new StringBuilder("WHERE 1 = 1");

    if (!string.IsNullOrWhiteSpace(city))
    {
        where.Append(" AND City = @City");
        command.Parameters.Add("@City", SqlDbType.VarChar, 50).Value = city;
    }

    if (!string.IsNullOrWhiteSpace(emailContains))
    {
        where.Append(" AND Email LIKE @Email");
        command.Parameters.Add("@Email", SqlDbType.VarChar, 152).Value = $"%{emailContains}%";
    }

    if (!string.IsNullOrWhiteSpace(nameContains))
    {
        where.Append(" AND FullName LIKE @Name");
        command.Parameters.Add("@Name", SqlDbType.VarChar, 102).Value = $"%{nameContains}%";
    }

    if (isActive is not null)
    {
        where.Append(" AND IsActive = @IsActive");
        command.Parameters.Add("@IsActive", SqlDbType.Bit).Value = isActive.Value;
    }

    return where.ToString();
}

static async Task<string> ReadRowsAsync(SqlCommand command)
{
    await using var reader = await command.ExecuteReaderAsync();
    return await FormatRowsAsync(reader);
}

static async Task<string> FormatRowsAsync(SqlDataReader reader)
{
    var rows = new StringBuilder("Id | FullName | Email | City | Country | SignupDate | IsActive | TotalOrders\n");
    while (await reader.ReadAsync())
    {
        rows.Append(
            $"{reader.GetInt32(0)} | {reader.GetString(1)} | {reader.GetString(2)} | " +
            $"{reader.GetString(3)} | {reader.GetString(4)} | {reader.GetDateTime(5):yyyy-MM-dd} | " +
            $"{reader.GetBoolean(6)} | {reader.GetInt32(7)}\n");
    }
    return rows.ToString();
}
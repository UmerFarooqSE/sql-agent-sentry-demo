# SQL Agent Token Tracing with Sentry (.NET)

A C# AI agent that answers questions about 20,000 customers, traced end to end with Sentry Agent Tracing.

**The finding:** when a tool returns raw rows, the agent's cost grows with the data until the provider rejects the request. When the database does the counting, every question costs about the same, whatever the answer.

| | Before: tool returns every row | After: tool returns a count |
|---|---|---|
| Runs that succeeded | 9 of 15 | 15 of 15 |
| Largest request | About 67,170 tokens (rejected) | 1,019 tokens |
| Tool result for "How many customers live in Dubai?" | 202.31 kB | 21 B |

## Contents

1. [How the Agent Works](#how-the-agent-works)
2. [The Two Tool Designs](#the-two-tool-designs)
3. [Results](#results)
4. [What Sentry Showed](#what-sentry-showed)
5. [How the Agent Is Traced](#how-the-agent-is-traced)
6. [Run It Yourself](#run-it-yourself)
7. [Safety](#safety)
8. [Apply This to Your Own Agent](#apply-this-to-your-own-agent)
9. [Honest Notes](#honest-notes)
10. [License](#license)

## How the Agent Works

```mermaid
flowchart LR
    Q[Question] --> M1[Model call 1]
    M1 -->|asks for a tool| T[C# tool]
    T -->|typed SQL| DB[(SQL Server)]
    DB --> T
    T -->|tool result| M2[Model call 2]
    M2 --> A[Answer]
```

1. The model never touches the database. It only asks for a tool by name.
2. The C# code runs the tool on your machine, with a read-only login.
3. **Whatever the tool returns goes into the model's context, and costs tokens.** That's the part this project measures.

## The Two Tool Designs

1. **Before:** one `search_customers` tool that returns every matching row. To answer "how many", the model has to read and count the rows itself. This is the common, naive design.
2. **After:** a `count_customers` tool, plus a `search_customers` tool that returns the total and at most 10 rows. The database does the counting, and the model gets one short line.

Both versions use the same 5 questions, the same model, the same system message and the same data.

## Results

3 runs per question per version, with `openai/gpt-oss-120b` on Groq's free tier, which allows 8,000 tokens per minute. Averages of the successful runs. Every answer that came back was correct.

| Question (correct answer) | Before | After | Change |
|---|---|---|---|
| Q1: How many customers live in Dubai? (1,819) | 0 of 3. Rejected: about 67,170 tokens requested | 3 of 3, 862 tokens | Failure to success |
| Q2: How many inactive customers live in London? (260) | 0 of 3. Rejected: about 9,504 tokens requested | 3 of 3, 870 tokens | Failure to success |
| Q3: How many customers are named Sara Khan? (44) | 3 of 3, 2,370 tokens | 3 of 3, 869 tokens | 63.4% fewer |
| Q4: How many customers named Zainab Khan live in Lahore? (4) | 3 of 3, 861 tokens | 3 of 3, 904 tokens | 5.1% more |
| Q5: Which city does omar.malik4@company.example live in? (Lahore) | 3 of 3, 721 tokens | 3 of 3, 1,012 tokens | 40.4% more |

What the numbers show:

1. **Before, the cost grows with the data.** 4 matching rows cost 861 tokens, 44 rows cost 2,370, and 260 rows were already too many to send.
2. **After, the cost is flat.** Every question cost between 862 and 1,012 tokens, whether the answer was 4 or 1,819.
3. **Counting rows makes the model think more.** Before the fix, Q3's output averaged 358 tokens while the model counted 44 rows. After the fix, it averaged 66.
4. **The fix has a small price.** For tiny results (Q4 and Q5), the "after" version costs more, because the model reads two tool descriptions instead of one.

The raw data for all 30 runs is in [results.csv](results.csv).

## What Sentry Showed

### The tool result that broke the "before" run

For "How many customers live in Dubai?", the `search_customers` tool returned 202.31 kB of rows. Sentry measured the size and recorded the output, with email addresses masked automatically.

![Sentry Agent Activity timeline: the search_customers tool returned 202.31 kB, and the next model call failed](docs/images/before-q1-tool-result.png)

### The failed model call

The second model call tried to send those rows back to the model. The provider rejected it with HTTP 413, and Sentry linked the error to the exact span.

![Sentry trace waterfall for the before version, with the failed model call and the HTTP 413 error](docs/images/before-q1-waterfall.png)

### The same question after the fix

`count_customers` returned 21 bytes: "1819 customers match." The SQL span shows the `COUNT(*)` query behind it.

![Sentry trace waterfall for the after version: count_customers returned 21 B](docs/images/after-q1-waterfall.png)

### All 30 measured runs

The AI Agents dashboard, filtered to the measured runs: 60 model calls, 30 tool calls and 27,252 tokens. These totals match results.csv: the 24 successful runs used 25,408 tokens, and the first calls of the 6 failed runs used the other 1,844.

![Sentry AI Agents dashboard for the 30 measured runs](docs/images/ai-agents-overview.png)

### The silent retry during setup

During my first setup check, with a different provider, the terminal showed nothing for almost 7 minutes. Sentry's issue showed why: "Retry failed after 4 tries." Each try hit the client's default timeout of 100 seconds. Program.cs now sets a 60-second timeout and 1 retry, prints the real error, and finishes every transaction in a `finally` block, so even failed runs reach Sentry.

![Sentry issue: Retry failed after 4 tries, each stopped by a 100-second timeout](docs/images/sentry-silent-retry.png)

## How the Agent Is Traced

The whole integration is three calls:

```csharp
IChatClient sentryClient = openAi.GetChatClient(llmModel)
    .AsIChatClient()
    .AddSentry(options => options.Experimental.AgentName = "SqlAgent");

IChatClient chatClient = new ChatClientBuilder(sentryClient)
    .UseFunctionInvocation()
    .Build();

var chatOptions = new ChatOptions
{
    ModelId = llmModel,
    Tools = [.. tools]
}.AddSentryToolInstrumentation();
```

1. `AddSentry()` traces every model call, with its tokens and timing. It must wrap the client **before** `UseFunctionInvocation()`.
2. `AddSentryToolInstrumentation()` traces every tool call, with its arguments, output and result size.
3. `Microsoft.Data.SqlClient` queries are traced automatically, so each SQL statement appears under its tool call.
4. Each run is a transaction named `sql-agent-before` or `sql-agent-after`, tagged with `version`, `question` and `run`, so runs can be filtered and compared in Sentry.
5. Sentry's agent tracing API is marked experimental, so the project suppresses the `SENTRY0001` diagnostic in the .csproj.

## Run It Yourself

### Requirements

1. [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
2. [SQL Server](https://www.microsoft.com/en-us/sql-server/sql-server-downloads), any edition. The free Express or Developer edition is enough.
3. [SQL Server Management Studio](https://learn.microsoft.com/ssms/download-sql-server-management-studio-ssms), or any tool that can run the SQL scripts.
4. A [Sentry account](https://sentry.io/signup/) (the free plan is enough) and a .NET project in it.
5. An API key for an OpenAI-compatible chat endpoint. The results above use [Groq](https://console.groq.com/keys) with `openai/gpt-oss-120b`.

### Tested With

1. .NET 10
2. Sentry 7.1.0 and Sentry.Extensions.AI 7.1.0
3. Microsoft.Extensions.AI 11.1.0 and Microsoft.Extensions.AI.OpenAI 11.1.0
4. Microsoft.Data.SqlClient 8.0.0
5. Microsoft.Extensions.Configuration.UserSecrets 11.0.1
6. Microsoft.Bcl.Cryptography 11.0.1, referenced directly to replace a vulnerable version that came in indirectly
7. Model: `openai/gpt-oss-120b` on Groq's free tier, measured on December 17, 2026 (UTC)

### Setup

1. Clone the repository:

```
git clone https://github.com/UmerFarooqSE/sql-agent-sentry-demo.git
```

2. In SQL Server Management Studio, run the scripts in the `sql` folder in order, with an admin login:
   1. `01-create-database.sql` creates the `SqlAgentDemo` database. Skip it to use an existing database.
   2. `02-create-agent-customers.sql` creates `dbo.AgentCustomers` with 20,000 generated customers. It produces exactly the same data every time, so your answers match the tables above.
   3. `03-create-read-only-user.sql` creates the `sql_agent_reader` login. Replace `CHOOSE_A_STRONG_PASSWORD` first.

3. In the project folder, store your settings as user secrets. They live outside the project folder, so they can't be committed:

```
dotnet user-secrets set "Llm:ApiKey" "YOUR_API_KEY"
dotnet user-secrets set "Llm:Model" "openai/gpt-oss-120b"
dotnet user-secrets set "Llm:Endpoint" "https://api.groq.com/openai/v1"
dotnet user-secrets set "Sentry:Dsn" "YOUR_SENTRY_DSN"
dotnet user-secrets set "Sql:ReadOnly" "Server=YOUR_SERVER;Database=SqlAgentDemo;User Id=sql_agent_reader;Password=YOUR_PASSWORD;TrustServerCertificate=True"
```

4. Build:

```
dotnet build
```

The provider lives entirely in the secrets. To use another OpenAI-compatible provider, change the three `Llm` values. No code changes are needed.

### Run

The first value picks the version, the second the number of runs per question, and the optional third a single question.

```
dotnet run -- before 3
dotnet run -- after 3
dotnet run -- before 1 Q1
```

1. A full run waits 65 seconds between runs, to stay under the free tier's tokens-per-minute limit.
2. Full runs append to `results.csv`. Single-question runs write to `results-demo.csv`, so they never mix with the measured data.
3. Each run prints one summary line: status, tokens in and out, seconds, tool calls and the answer.

### Where to Look in Sentry

1. **Explore, Traces:** filter with `question:Q1` to compare the two versions side by side.
2. **A trace's Agent Activity, Timeline:** select the tool call to see its arguments, output and result size.
3. **Dashboards, AI Agents Overview:** model calls, tool calls and tokens across all runs.

## Safety

1. **Read-only access.** The agent connects with a login in the `db_datareader` role. It can't insert, update or delete anything.
2. **No secrets reach the model.** The model never sees the connection string. It only sees the text each tool returns.
3. **Typed SQL parameters.** The model's filter values are passed as typed parameters, so they can't change the query.
4. **No real people in the data.** Every email address uses the reserved `.example` domain, which can never be a real address.

## Apply This to Your Own Agent

These lessons work in any language and with any model:

1. **Treat tool output as part of your prompt.** Everything a tool returns is sent to the model, and often sent again on later calls.
2. **Let the database do the math.** For "how many", "how much" and "what's the average", return the result, not the rows.
3. **Cap every list.** Return a total plus a small sample, never an unbounded list.
4. **Measure the tool result size, not just the tokens.** A tool result that grows with your data is a failure waiting for the data to grow.
5. **Test with realistic data volumes.** The "before" design worked perfectly on small results, which is exactly how this bug reaches production.

## Honest Notes

1. **The "before" failures are specific to this setup.** On a provider with higher limits, the large requests would likely succeed, but each one would cost about 67,000 tokens instead of about 860.
2. **The requested token numbers come from the provider's error messages,** not from completed model calls. For Q1 they ranged from 66,886 to 67,723 across the 3 runs.
3. **The "after" answers are shorter,** and sometimes repeat the tool's wording, like "44 customers match." They are all correct. Changing the system message would fix the style, but it would also make the comparison unfair, so it stayed the same for both versions.
4. **The provider cached part of the input during testing.** This doesn't change the token comparison, but it can lower the real cost.
5. **3 runs per question is a small sample.** The numbers were very consistent between runs, but they come from one model on one provider, measured on December 17, 2026 (UTC).
6. **Speed is not compared for failed runs.** They ended quickly only because the provider rejected them.

## License

This project is licensed under the MIT License.

![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)
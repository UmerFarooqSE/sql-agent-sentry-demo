-- The agent connects with this login. It can only read data.
-- Replace CHOOSE_A_STRONG_PASSWORD before running.
USE master;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = 'sql_agent_reader')
    CREATE LOGIN sql_agent_reader WITH PASSWORD = 'CHOOSE_A_STRONG_PASSWORD';
GO

USE SqlAgentDemo;
GO

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = 'sql_agent_reader')
    CREATE USER sql_agent_reader FOR LOGIN sql_agent_reader;
GO

ALTER ROLE db_datareader ADD MEMBER sql_agent_reader;
GO
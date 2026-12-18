-- Skip this file if you want to use an existing database.
IF DB_ID('SqlAgentDemo') IS NULL
    CREATE DATABASE SqlAgentDemo;
GO
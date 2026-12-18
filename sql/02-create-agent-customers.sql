USE SqlAgentDemo;
GO

IF OBJECT_ID('dbo.AgentCustomers') IS NOT NULL
    DROP TABLE dbo.AgentCustomers;
GO

CREATE TABLE dbo.AgentCustomers
(
    Id          int IDENTITY(1,1) PRIMARY KEY,
    FullName    varchar(100) NOT NULL,
    Email       varchar(150) NOT NULL,
    City        varchar(50)  NOT NULL,
    Country     varchar(50)  NOT NULL,
    SignupDate  date         NOT NULL,
    IsActive    bit          NOT NULL,
    TotalOrders int          NOT NULL
);
GO

WITH Numbers AS
(
    SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
    FROM sys.all_objects AS a
    CROSS JOIN sys.all_objects AS b
),
FirstNames AS
(
    SELECT * FROM (VALUES
        (0, 'Ahmed'), (1, 'Sara'), (2, 'Ali'), (3, 'Fatima'), (4, 'Omar'),
        (5, 'Aisha'), (6, 'Hassan'), (7, 'Zainab'), (8, 'Bilal'), (9, 'Maryam'),
        (10, 'John'), (11, 'Emma'), (12, 'David'), (13, 'Olivia'), (14, 'Michael'),
        (15, 'Sophia'), (16, 'Daniel'), (17, 'Mia'), (18, 'James'), (19, 'Lina')
    ) AS v (i, Name)
),
LastNames AS
(
    SELECT * FROM (VALUES
        (0, 'Khan'), (1, 'Ahmed'), (2, 'Ali'), (3, 'Hussain'), (4, 'Sheikh'),
        (5, 'Malik'), (6, 'Qureshi'), (7, 'Siddiqui'), (8, 'Raza'), (9, 'Iqbal'),
        (10, 'Smith'), (11, 'Johnson'), (12, 'Brown'), (13, 'Taylor'), (14, 'Wilson'),
        (15, 'Davies'), (16, 'Evans'), (17, 'Thomas'), (18, 'Roberts'), (19, 'Walker'),
        (20, 'Al-Harbi'), (21, 'Al-Mansouri'), (22, 'Haddad')
    ) AS v (i, Name)
),
Cities AS
(
    SELECT * FROM (VALUES
        (0, 'Karachi', 'Pakistan'), (1, 'Lahore', 'Pakistan'), (2, 'Islamabad', 'Pakistan'),
        (3, 'Dubai', 'United Arab Emirates'), (4, 'Abu Dhabi', 'United Arab Emirates'),
        (5, 'Riyadh', 'Saudi Arabia'), (6, 'Jeddah', 'Saudi Arabia'),
        (7, 'London', 'United Kingdom'), (8, 'Toronto', 'Canada'),
        (9, 'Berlin', 'Germany'), (10, 'Sydney', 'Australia')
    ) AS v (i, City, Country)
),
Domains AS
(
    SELECT * FROM (VALUES
        (0, 'mailbox.example'), (1, 'mailbox.example'), (2, 'mailbox.example'),
        (3, 'inbox.example'), (4, 'inbox.example'),
        (5, 'webmail.example'), (6, 'company.example')
    ) AS v (i, Domain)
)
INSERT INTO dbo.AgentCustomers (FullName, Email, City, Country, SignupDate, IsActive, TotalOrders)
SELECT
    f.Name + ' ' + l.Name,
    LOWER(f.Name) + '.' + LOWER(REPLACE(l.Name, '-', '')) + CAST(nb.n AS varchar(10)) + '@' + d.Domain,
    c.City,
    c.Country,
    DATEADD(DAY, -((nb.n * 37) % 1460), CAST('2026-12-01' AS date)),
    CASE WHEN nb.n % 7 = 0 THEN 0 ELSE 1 END,
    (nb.n * 13) % 50
FROM Numbers AS nb
JOIN FirstNames AS f ON f.i = nb.n % 20
JOIN LastNames  AS l ON l.i = (nb.n * 7) % 23
JOIN Cities     AS c ON c.i = (nb.n * 3) % 11
JOIN Domains    AS d ON d.i = (nb.n * 5) % 7
ORDER BY nb.n;
GO
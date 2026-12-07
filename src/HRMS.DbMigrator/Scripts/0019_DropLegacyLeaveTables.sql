-- Drop the legacy leave tables from 0010 that no code uses: [leave].History and [leave].Requests.
-- Development held 4 History rows (leave-type setup from the retired design); they were exported to the git-ignored
-- .local/archive folder before this script was written. Requests is dropped only when nothing but History references it.

IF OBJECT_ID(N'[leave].History', N'U') IS NOT NULL
    DROP TABLE [leave].History;
GO

-- Dynamic SQL: the table may already be gone (0014 drops it when empty), and a static reference would fail to compile.
IF OBJECT_ID(N'[leave].Requests', N'U') IS NOT NULL
   AND NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE referenced_object_id=OBJECT_ID(N'[leave].Requests'))
    EXEC(N'IF NOT EXISTS(SELECT 1 FROM [leave].Requests) DROP TABLE [leave].Requests;');
GO

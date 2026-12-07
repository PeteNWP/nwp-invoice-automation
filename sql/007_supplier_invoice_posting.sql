SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.SupplierInvoicePostingOutbox', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SupplierInvoicePostingOutbox
    (
        Id bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_SupplierInvoicePostingOutbox PRIMARY KEY,
        CapturedDocumentId uniqueidentifier NOT NULL,
        TargetOID uniqueidentifier NOT NULL,
        Status tinyint NOT NULL CONSTRAINT DF_SupplierInvoicePostingOutbox_Status DEFAULT (0),
        Attempts int NOT NULL CONSTRAINT DF_SupplierInvoicePostingOutbox_Attempts DEFAULT (0),
        NextAttemptAt datetime2(0) NULL,
        StartedAt datetime2(0) NULL,
        PostedAt datetime2(0) NULL,
        LastError nvarchar(2000) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_SupplierInvoicePostingOutbox_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_SupplierInvoicePostingOutbox_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT UQ_SupplierInvoicePostingOutbox_Document_Target UNIQUE (CapturedDocumentId, TargetOID),
        CONSTRAINT FK_SupplierInvoicePostingOutbox_CapturedDocument FOREIGN KEY (CapturedDocumentId)
            REFERENCES dbo.CapturedDocument(Id)
    );
    -- An approved captured document has one durable ERP target row. This also makes enqueue retries idempotent.
    CREATE UNIQUE INDEX UX_SupplierInvoicePostingOutbox_CapturedDocument
        ON dbo.SupplierInvoicePostingOutbox(CapturedDocumentId);
    CREATE INDEX IX_SupplierInvoicePostingOutbox_Work
        ON dbo.SupplierInvoicePostingOutbox(Status, NextAttemptAt, Id);
END;

COMMIT TRANSACTION;

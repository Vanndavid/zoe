CREATE TABLE "ActivityEvents" (
    "EventId" TEXT NOT NULL CONSTRAINT "PK_ActivityEvents" PRIMARY KEY,
    "Timestamp" INTEGER NOT NULL,
    "Source" TEXT NOT NULL,
    "Type" TEXT NOT NULL,
    "Payload" TEXT NOT NULL,
    "Confidence" REAL NOT NULL,
    "SessionId" TEXT NULL,
    "CorrelationId" TEXT NULL,
    "Metadata" TEXT NOT NULL
);


CREATE TABLE "Goals" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_Goals" PRIMARY KEY,
    "Name" TEXT NOT NULL,
    "Description" TEXT NOT NULL,
    "Priority" INTEGER NOT NULL,
    "IsActive" INTEGER NOT NULL,
    "CreatedAt" INTEGER NOT NULL,
    "CompletedAt" INTEGER NULL
);


CREATE TABLE "Memories" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_Memories" PRIMARY KEY,
    "Category" TEXT NOT NULL,
    "Summary" TEXT NOT NULL,
    "RelevanceScore" REAL NOT NULL,
    "CreatedAt" INTEGER NOT NULL,
    "LastReferencedAt" INTEGER NULL,
    "ReferenceCount" INTEGER NOT NULL
);


CREATE TABLE "UserSettings" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY,
    "MonitoringEnabled" INTEGER NOT NULL,
    "AutoStartWithWindows" INTEGER NOT NULL,
    "WorkDayStart" INTEGER NOT NULL,
    "WorkDayEnd" INTEGER NOT NULL,
    "LifeProfile" TEXT NOT NULL,
    "InterventionCooldownMinutes" INTEGER NOT NULL,
    "UpdatedAt" INTEGER NOT NULL
);


CREATE INDEX "IX_ActivityEvents_SessionId" ON "ActivityEvents" ("SessionId");


CREATE INDEX "IX_ActivityEvents_Timestamp" ON "ActivityEvents" ("Timestamp");


CREATE INDEX "IX_ActivityEvents_Type" ON "ActivityEvents" ("Type");


CREATE INDEX "IX_Goals_IsActive" ON "Goals" ("IsActive");


CREATE INDEX "IX_Memories_Category" ON "Memories" ("Category");


CREATE INDEX "IX_Memories_RelevanceScore" ON "Memories" ("RelevanceScore");



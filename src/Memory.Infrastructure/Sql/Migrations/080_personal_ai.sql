CREATE TABLE public.personal_ai_profiles (
    "Tenant" uuid NOT NULL, "Owner" uuid NOT NULL, "Version" bigint NOT NULL,
    "Config" text NOT NULL, "Cipher" text NOT NULL,
    "Due" timestamptz, "LastFull" timestamptz, "Since" timestamptz, "Reviewed" text[] NOT NULL DEFAULT '{}',
    PRIMARY KEY ("Tenant", "Owner")
);
CREATE INDEX ix_personal_ai_due ON public.personal_ai_profiles ("Due") WHERE "Due" IS NOT NULL;

CREATE TABLE public.personal_ai_jobs (
    "Tenant" uuid NOT NULL, "Owner" uuid NOT NULL, "Id" uuid NOT NULL, "Version" bigint NOT NULL,
    "Created" timestamptz NOT NULL, "Updated" timestamptz NOT NULL, "Slot" timestamptz,
    "Status" text NOT NULL, "Message" text NOT NULL, "Verification" text, "Processed" integer NOT NULL,
    "Skipped" integer NOT NULL, "Tokens" integer NOT NULL, "Usd" numeric,
    PRIMARY KEY ("Tenant", "Owner", "Id"),
    UNIQUE ("Tenant", "Owner", "Slot"),
    FOREIGN KEY ("Tenant", "Owner") REFERENCES public.personal_ai_profiles ("Tenant", "Owner")
);
CREATE UNIQUE INDEX ux_personal_ai_active ON public.personal_ai_jobs ("Tenant", "Owner")
    WHERE "Status" IN ('Pending','Running');
CREATE INDEX ix_personal_ai_queued ON public.personal_ai_jobs ("Status", "Updated");
CREATE INDEX ix_personal_ai_usage ON public.personal_ai_jobs ("Tenant","Owner","Created");

CREATE TABLE public.personal_ai_decisions (
    "Tenant" uuid NOT NULL, "Owner" uuid NOT NULL, "Id" uuid NOT NULL, "Job" uuid NOT NULL,
    "Created" timestamptz NOT NULL, "Status" text NOT NULL, "Payload" text NOT NULL, "Receipt" text,
    PRIMARY KEY ("Tenant", "Owner", "Id"),
    FOREIGN KEY ("Tenant", "Owner", "Job") REFERENCES public.personal_ai_jobs ("Tenant", "Owner", "Id")
);
CREATE INDEX ix_personal_ai_decisions ON public.personal_ai_decisions ("Tenant", "Owner", "Created");

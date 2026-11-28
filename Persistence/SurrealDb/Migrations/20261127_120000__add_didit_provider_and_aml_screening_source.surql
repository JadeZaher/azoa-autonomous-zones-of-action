-- Didit joins the admitted KYC providers, and AML evidence records which screening source produced it
-- (provider-neutral screening, Services/Kyc/AGENTS.md §screening-sources). kyc_identity,
-- kyc_screening_result and kyc_screening_monitor are frozen in ../CompatibilityBaselines at their
-- pre-change goldens; this forward migration converges them (and the kyc_submission baseline) to the
-- current POCOs. All changes are additive. See ../AGENTS.md §compatibility-baselines.
DEFINE PARAM OVERWRITE $kyc_submission_provider VALUE ["MANUAL", "VERIFF", "GENERIC_HOSTED", "IDENTOMAT", "DIDIT"];
DEFINE PARAM OVERWRITE $kyc_identity_provider VALUE ["MANUAL", "VERIFF", "GENERIC_HOSTED", "IDENTOMAT", "DIDIT"];
DEFINE FIELD OVERWRITE suspended_at ON TABLE kyc_submission TYPE option<datetime>;
DEFINE FIELD OVERWRITE suspension_reason ON TABLE kyc_submission TYPE option<string>;
DEFINE FIELD OVERWRITE screening_source ON TABLE kyc_screening_result TYPE option<string>;
DEFINE FIELD OVERWRITE provider_reference ON TABLE kyc_screening_result TYPE option<string>;
DEFINE FIELD OVERWRITE provider_decision ON TABLE kyc_screening_result TYPE option<string>;
DEFINE FIELD OVERWRITE screening_source ON TABLE kyc_screening_monitor TYPE option<string>;
DEFINE FIELD OVERWRITE reference_kind ON TABLE kyc_screening_monitor TYPE option<string>;
-- Before this migration Identomat was the only screening source, so every existing row is its evidence.
UPDATE kyc_screening_result SET screening_source = "identomat" WHERE screening_source = NONE;
UPDATE kyc_screening_monitor SET screening_source = "identomat" WHERE screening_source = NONE;

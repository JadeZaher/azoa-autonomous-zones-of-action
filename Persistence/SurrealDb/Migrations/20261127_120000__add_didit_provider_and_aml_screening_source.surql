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
DEFINE FIELD OVERWRITE sequence ON TABLE kyc_screening_result TYPE option<int>;
DEFINE FIELD OVERWRITE healed_out_of_order ON TABLE kyc_screening_result TYPE option<bool>;
DEFINE FIELD OVERWRITE recipe_two_person_key ON TABLE kyc_identity TYPE option<string>;
DEFINE INDEX OVERWRITE kyc_identity_scope_recipe_two ON TABLE kyc_identity FIELDS tenant_scope, recipe_two_person_key;
DEFINE FIELD OVERWRITE screening_source ON TABLE kyc_screening_monitor TYPE option<string>;
DEFINE FIELD OVERWRITE reference_kind ON TABLE kyc_screening_monitor TYPE option<string>;
-- Every statement below is idempotent and ordered so that a failure at any point leaves a state a re-run completes:
-- fields first, then backfills guarded by `= NONE`, the UNIQUE index last.
-- Before this migration Identomat was the only screening source, so every non-operator row is its evidence.
UPDATE kyc_screening_result SET screening_source = "identomat" WHERE screening_source = NONE AND policy_version != "azoa-manual-review-v1";
UPDATE kyc_screening_monitor SET screening_source = "identomat" WHERE screening_source = NONE;
-- Per-lineage sequence: unsequenced rows are numbered after the lineage's current max in (screened_at, created_date, id)
-- order -- exactly the old screened_at order with deterministic tie-breaks -- in one transaction. Lineage-less rows
-- keep (NONE, NONE), which never conflicts in a SurrealDB UNIQUE index (verified on 3.2.0). The same statements are
-- Persistence/SurrealDb/Maintenance/resequence_kyc_screening_result.surql, re-runnable after old pods drain.
BEGIN TRANSACTION;
LET $kyc_sequence_plan = (SELECT id, ((SELECT VALUE sequence FROM kyc_screening_result WHERE lineage_key = $parent.lineage_key AND type::is_int(sequence) ORDER BY sequence DESC LIMIT 1)[0] ?? 0) + count((SELECT id FROM kyc_screening_result WHERE lineage_key = $parent.lineage_key AND sequence = NONE AND (screened_at < $parent.screened_at OR (screened_at = $parent.screened_at AND (created_date < $parent.created_date OR (created_date = $parent.created_date AND id < $parent.id)))))) + 1 AS seq, screened_at, (SELECT VALUE screened_at FROM kyc_screening_result WHERE lineage_key = $parent.lineage_key AND type::is_int(sequence) ORDER BY sequence DESC LIMIT 1)[0] AS head_at FROM kyc_screening_result WHERE sequence = NONE AND type::is_string(lineage_key));
FOR $kyc_sequence_row IN $kyc_sequence_plan { UPDATE $kyc_sequence_row.id SET sequence = $kyc_sequence_row.seq, healed_out_of_order = ($kyc_sequence_row.head_at != NONE AND $kyc_sequence_row.screened_at < $kyc_sequence_row.head_at); };
COMMIT TRANSACTION;
DEFINE INDEX OVERWRITE kyc_screening_result_lineage_sequence ON TABLE kyc_screening_result FIELDS lineage_key, sequence UNIQUE;

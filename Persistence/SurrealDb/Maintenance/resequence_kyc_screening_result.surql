-- Re-runnable repair: sequences every unsequenced kyc_screening_result row after its lineage's current max, in
-- (screened_at, created_date, id) order, in one transaction. Run after the previous API version is fully drained
-- (conductor/RUNBOOK.md §KYC deploy order). Idempotent: a second run changes nothing. Writers also heal their own
-- lineage on every AML write (SurrealKycScreeningStore.AssignSequence).
BEGIN TRANSACTION;
LET $kyc_sequence_plan = (SELECT id, ((SELECT VALUE sequence FROM kyc_screening_result WHERE lineage_key = $parent.lineage_key AND type::is_int(sequence) ORDER BY sequence DESC LIMIT 1)[0] ?? 0) + count((SELECT id FROM kyc_screening_result WHERE lineage_key = $parent.lineage_key AND sequence = NONE AND (screened_at < $parent.screened_at OR (screened_at = $parent.screened_at AND (created_date < $parent.created_date OR (created_date = $parent.created_date AND id < $parent.id)))))) + 1 AS seq, screened_at, (SELECT VALUE screened_at FROM kyc_screening_result WHERE lineage_key = $parent.lineage_key AND type::is_int(sequence) ORDER BY sequence DESC LIMIT 1)[0] AS head_at FROM kyc_screening_result WHERE sequence = NONE AND type::is_string(lineage_key));
FOR $kyc_sequence_row IN $kyc_sequence_plan { UPDATE $kyc_sequence_row.id SET sequence = $kyc_sequence_row.seq, healed_out_of_order = ($kyc_sequence_row.head_at != NONE AND $kyc_sequence_row.screened_at < $kyc_sequence_row.head_at); };
COMMIT TRANSACTION;

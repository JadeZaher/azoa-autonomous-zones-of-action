-- member-rbac-approval-workflows Phase 1, owner decision D1: every published (public + Active) Open workflow keeps "any member may
-- run" as a visible, revocable workflow_access_grant; an InviteOnly workflow gets a member grant per invited user; nothing else gets
-- a non-owner grant (only published = public + Active workflows; run_access NONE counts as Open, as the app reads it; invite links
-- in any form user:<hex>, user:⟨hex⟩, bare or dashed hex normalise to one subject; never a row for the owner). Grant rows only project run_access/invited_user_ids and can only narrow them (Services/Actions/Approvals/AGENTS.md
-- §run-grants). Record id = first 32 hex of SHA-256("<action hex>|<subject>"), equal to WorkflowAccessGrants.GrantId. Invitees are
-- stored as "user:<hex>" strings. Set-based on purpose (no FOR/LET blocks); rows with no owner are skipped. INSERT IGNORE: re-applying
-- never overwrites a row, so an owner's later revocation stands. Data only: workflow_access_grant is a new generated table.
INSERT IGNORE INTO workflow_access_grant (
    SELECT
        string::slice(crypto::sha256(<string> record::id(id) + "|any-member"), 0, 32) AS id,
        <string> record::id(id) AS action_id,
        "any-member" AS subject,
        "workflow.run" AS permission,
        "grandfathered" AS source,
        <string> record::id(user_id) AS granted_by,
        time::now() AS granted_at
    FROM action
    WHERE is_public = true AND status = "Active" AND (run_access ?? "Open") = "Open" AND user_id != NONE
);

INSERT IGNORE INTO workflow_access_grant (
    SELECT
        string::slice(crypto::sha256(action_key + "|member:" + invitee_key), 0, 32) AS id,
        action_key AS action_id,
        "member:" + invitee_key AS subject,
        "workflow.run" AS permission,
        "invite" AS source,
        owner_key AS granted_by,
        time::now() AS granted_at
    FROM (
        SELECT
            <string> record::id(id) AS action_key,
            <string> record::id(user_id) AS owner_key,
            string::lowercase(string::replace(string::replace(string::replace(string::replace(<string> invitee, "user:", ""), "⟨", ""), "⟩", ""), "-", "")) AS invitee_key
        FROM (
            SELECT id, user_id, invited_user_ids AS invitee FROM action
            WHERE is_public = true AND status = "Active" AND run_access = "InviteOnly" AND user_id != NONE
                AND array::len(invited_user_ids ?? []) > 0
            SPLIT invitee
        )
    )
    WHERE invitee_key != "" AND invitee_key != owner_key
);

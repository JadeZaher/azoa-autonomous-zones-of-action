-- member-rbac-approval-workflows Phase 1, owner decision D1: every published Open workflow keeps "any member may run" as a
-- visible, revocable workflow_access_grant; an InviteOnly workflow gets a member grant per invited user; nothing else gets a
-- non-owner grant. Grant rows are the visible projection of run_access/invited_user_ids and can only narrow them. Record id = first 32 hex of
-- SHA-256("<action hex>|<subject>") (invites are stored as "user:<hex>" links), identical to WorkflowAccessGrants.GrantId, so the app and this file agree.
-- INSERT IGNORE: re-applying never overwrites a row (an owner's later revocation stands). See
-- Services/Actions/Approvals/AGENTS.md §run-grants. Data only: workflow_access_grant is a new generated table.
FOR $action IN (SELECT id, user_id, is_public, status, run_access, invited_user_ids FROM action) {
    LET $key = <string> record::id($action.id);
    LET $owner = <string> record::id($action.user_id);
    IF $action.is_public = true AND $action.status = "Active" AND $action.run_access = "Open" {
        INSERT IGNORE INTO workflow_access_grant {
            id: string::slice(crypto::sha256($key + "|any-member"), 0, 32),
            action_id: $key, subject: "any-member", permission: "workflow.run", source: "grandfathered",
            granted_by: $owner, granted_at: time::now()
        };
    };
    FOR $link IN (IF $action.run_access = "InviteOnly" { $action.invited_user_ids ?? [] } ELSE { [] }) {
        LET $member = string::replace(<string> $link, "user:", "");
        INSERT IGNORE INTO workflow_access_grant {
            id: string::slice(crypto::sha256($key + "|member:" + $member), 0, 32),
            action_id: $key, subject: "member:" + $member, permission: "workflow.run", source: "invite",
            granted_by: $owner, granted_at: time::now()
        };
    };
};

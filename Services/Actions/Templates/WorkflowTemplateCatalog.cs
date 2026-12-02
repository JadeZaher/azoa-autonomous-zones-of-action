using AZOA.WebAPI.Models.Actions;

namespace AZOA.WebAPI.Services.Actions.Templates;

/// <summary>Built-in workflow templates; see Services/Actions/Templates/AGENTS.md.</summary>
public static class WorkflowTemplateCatalog
{
    /// <summary>Owner of every seeded template (not a login; runs are always owned by the member who starts them).</summary>
    public static readonly Guid SystemOwnerId = Guid.Parse("00000000-0000-0000-0000-0000a2a0a2a0");

    public const string MetadataTemplateId = "template.id";
    public const string MetadataGuide = "template.guide";

    private const string Currency = "USD";

    private static Dictionary<string, object?> Cfg(params (string Key, object? Value)[] pairs)
        => pairs.ToDictionary(p => p.Key, p => p.Value);

    private static Dictionary<string, object?> Bind(string path) => new() { ["$from"] = path };

    private static WorkflowTemplateStep Open(string key, string label, string name, string cents, string does, string to, bool entry = true)
        => new(key, ActionNodeType.LoanOpen, label, does, "Nothing; the amount is set in this step.",
            "A ledger holding the amount owed. Later steps receive its id.",
            Cfg(("principal", cents), ("currencyCode", Currency), ("currencyKind", "FiatCurrency"), ("name", name)),
            Event: new WorkflowStepEvent($"Opened ledger: {name}", To: to, Amount: cents), IsEntry: entry);

    private static WorkflowTemplateStep Record(string key, string label, string loanPath, string cents, string reference, string does, string from, string to)
        => new(key, ActionNodeType.LoanRepaymentRecord, label, does, "The ledger id from an earlier step.",
            "The same ledger with this amount recorded and the new outstanding balance.",
            Cfg(("loanHolonId", Bind(loanPath)), ("amount", cents), ("reference", reference)),
            Event: new WorkflowStepEvent(label, From: from, To: to, Amount: cents));

    private static WorkflowTemplateStep Balance(string key, string loanPath)
        => new(key, ActionNodeType.LoanBalance, "Check what is still owed", "Reads the ledger and reports what is paid and what is outstanding.",
            "The ledger id from an earlier step.", "Principal, total paid and outstanding balance.",
            Cfg(("loanHolonId", Bind(loanPath))));

    private static WorkflowTemplateStep Gate(string key, string label, string does, string predicate, Dictionary<string, object?>? reads = null)
        => new(key, ActionNodeType.GateCheck, label, does, "A value from an earlier step or a fixed test value.",
            "Passes, or fails so that the recovery step runs instead.",
            Cfg(("predicate", predicate), ("reads", reads ?? new Dictionary<string, object?>())));

    private static WorkflowTemplateStep Note(string key, string label, string text, bool terminal = true)
        => new(key, ActionNodeType.HolonCreate, label, "Creates a record of the outcome.", "Nothing.", "A new record you can find under your holons.",
            Cfg(("name", text), ("description", text), ("providerName", "AZOA")), IsTerminal: terminal);

    private static WorkflowTemplateStep Pause(string key, string label, string waitsFor, WorkflowWait wait)
        => new(key, ActionNodeType.Condition, label, "Pauses the run until the condition below is met.", "Nothing.", "Nothing; it only lets the run continue.",
            Cfg(("_workflow", new Dictionary<string, object?>
            {
                ["advance"] = wait.Mode, ["gateId"] = wait.GateId, ["resumeInSeconds"] = wait.ResumeInSeconds,
            }.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value))),
            WaitsFor: waitsFor, Wait: wait);

    private static WorkflowTemplateEdge Next(string from, string to) => new(from, to);
    private static WorkflowTemplateEdge OnFail(string from, string to) => new(from, to, ActionEdgeType.OnFailure);

    private static IReadOnlyList<WorkflowTemplateEdge> Chain(params string[] keys)
        => keys.Zip(keys.Skip(1), Next).ToList();

    private const string PaidInFull = "upstream.Check_balance.outstanding == '0'";

    /// <summary>Templates whose full run did not finish in the integration harness; they stay listed, with the reason.</summary>
    private static readonly HashSet<string> Stalling = ["instalment-plan", "milestone-payout", "contributor-payroll", "crowdfunding-threshold"];

    public static IReadOnlyList<WorkflowTemplate> All { get; } = MarkUnavailable(
    [
        new("invoice-and-payment", "Invoice and part payment", "Open an invoice, record a payment against it and read what is still owed.",
            WorkflowComplexity.Starter, [],
            "A freelancer invoices 120.00 and the client pays 50.00 up front.",
            ["Invoice opened for 120.00", "Payment of 50.00 recorded", "Balance read: 70.00 outstanding"],
            ["Change the invoice or payment amount in the step settings (amounts are in cents).", "Add more payment steps before the balance check for further part payments."],
            ["no-cycles", "entry-marked", "terminal-marked", "inputs-from-earlier-steps"],
            "The ledger records facts; it does not move money.",
            [Open("Open_invoice", "Open the invoice", "Invoice 1001", "12000", "Creates the invoice ledger.", "Client"),
             Record("Record_payment", "Record the client's payment", "upstream.Open_invoice.loanId", "5000", "pay-1001-a", "Adds a payment to the invoice ledger.", "Client", "Freelancer"),
             Balance("Check_balance", "upstream.Record_payment.loanId") with { IsTerminal = true }],
            Chain("Open_invoice", "Record_payment", "Check_balance")),

        new("paid-in-full-receipt", "Invoice paid in full, receipt issued", "Pay an invoice in full and issue a receipt; otherwise flag it as unpaid.",
            WorkflowComplexity.Starter, [],
            "A shop invoices 80.00, the customer pays it, and a receipt is issued only when nothing is owed.",
            ["Invoice opened for 80.00", "Payment of 80.00 recorded", "Receipt record created"],
            ["Lower the payment amount to see the unpaid branch run instead.", "Replace the receipt step with another record or event."],
            ["single-failure-arm", "failure-needs-recovery-arm", "inputs-from-earlier-steps", "single-next-step"],
            "The receipt is a record, not a token.",
            [Open("Open_invoice", "Open the invoice", "Invoice 1002", "8000", "Creates the invoice ledger.", "Customer"),
             Record("Record_payment", "Record the customer's payment", "upstream.Open_invoice.loanId", "8000", "pay-1002", "Adds the payment to the ledger.", "Customer", "Shop"),
             Balance("Check_balance", "upstream.Record_payment.loanId"),
             Gate("Fully_paid", "Is the invoice fully paid?", "Passes only when nothing is outstanding.", PaidInFull),
             Note("Issue_receipt", "Issue the receipt", "Receipt for invoice 1002"),
             Note("Flag_unpaid", "Flag the invoice as unpaid", "Invoice 1002 still unpaid")],
            [..Chain("Open_invoice", "Record_payment", "Check_balance", "Fully_paid", "Issue_receipt"), OnFail("Fully_paid", "Flag_unpaid")]),

        new("instalment-plan", "Instalment plan", "Collect an invoice in three payments, each confirmed by you before it is recorded.",
            WorkflowComplexity.Intermediate, [],
            "A customer pays 300.00 in three instalments of 100.00; you confirm each one arrived.",
            ["Plan opened for 300.00", "Three payments of 100.00 recorded, one after each confirmation", "Plan closed when nothing is outstanding"],
            ["Add or remove confirm and record pairs for more or fewer instalments.", "Change each amount; the total of payments may never exceed the plan."],
            ["manual-wait", "single-next-step", "no-cycles", "inputs-from-earlier-steps"],
            "A pause waits for a person; it cannot wait for a date and a person at once.",
            [Open("Open_plan", "Open the plan", "Instalment plan", "30000", "Creates the plan ledger.", "Customer"),
             Pause("Confirm_payment_1", "Confirm payment 1 arrived", "You pressing Continue.", new(WorkflowWait.Manual)),
             Record("Record_payment_1", "Record payment 1", "run.Open_plan.loanId", "10000", "plan-1", "Adds payment 1.", "Customer", "You"),
             Pause("Confirm_payment_2", "Confirm payment 2 arrived", "You pressing Continue.", new(WorkflowWait.Manual)),
             Record("Record_payment_2", "Record payment 2", "run.Open_plan.loanId", "10000", "plan-2", "Adds payment 2.", "Customer", "You"),
             Pause("Confirm_payment_3", "Confirm payment 3 arrived", "You pressing Continue.", new(WorkflowWait.Manual)),
             Record("Record_payment_3", "Record payment 3", "run.Open_plan.loanId", "10000", "plan-3", "Adds payment 3.", "Customer", "You"),
             Balance("Check_balance", "upstream.Record_payment_3.loanId"),
             Gate("Plan_complete", "Is the plan fully paid?", "Passes only when nothing is outstanding.", PaidInFull),
             Note("Close_plan", "Close the plan", "Instalment plan complete"),
             Note("Flag_short", "Flag the plan as short", "Instalment plan not fully paid")],
            [..Chain("Open_plan", "Confirm_payment_1", "Record_payment_1", "Confirm_payment_2", "Record_payment_2", "Confirm_payment_3", "Record_payment_3", "Check_balance", "Plan_complete", "Close_plan"),
             OnFail("Plan_complete", "Flag_short")]),

        new("milestone-payout", "Milestone payout", "Pay a budget out in tranches as each milestone is approved; hold back a tranche whose evidence is rejected.",
            WorkflowComplexity.Intermediate, [],
            "A 900.00 grant pays three tranches of 300.00. Milestones 1 and 2 are approved by you; milestone 3's evidence is rejected.",
            ["Budget opened for 900.00", "Tranche 1 and 2 of 300.00 recorded after approval", "Tranche 3 held back; 300.00 stays outstanding"],
            ["Set the evidence value to true to pay tranche 3 as well.", "Add milestones by repeating an approve and pay pair."],
            ["manual-wait", "failure-needs-recovery-arm", "single-failure-arm", "inputs-from-earlier-steps"],
            "Approval is you pressing Continue; there is no separate approver role.",
            [Open("Open_budget", "Open the budget", "Grant budget", "90000", "Creates the budget ledger.", "Grantee"),
             Pause("Approve_milestone_1", "Approve milestone 1", "You pressing Continue.", new(WorkflowWait.Manual)),
             Record("Pay_tranche_1", "Pay tranche 1", "run.Open_budget.loanId", "30000", "tranche-1", "Records tranche 1 as paid.", "Funder", "Grantee"),
             Pause("Approve_milestone_2", "Approve milestone 2", "You pressing Continue.", new(WorkflowWait.Manual)),
             Record("Pay_tranche_2", "Pay tranche 2", "run.Open_budget.loanId", "30000", "tranche-2", "Records tranche 2 as paid.", "Funder", "Grantee"),
             Gate("Evidence_accepted", "Is milestone 3 evidence accepted?", "Passes only when the evidence value is true.", "reads.evidenceAccepted == true",
                 new() { ["evidenceAccepted"] = false }),
             Record("Pay_tranche_3", "Pay tranche 3", "run.Open_budget.loanId", "30000", "tranche-3", "Records tranche 3 as paid.", "Funder", "Grantee") with { IsTerminal = true },
             Note("Hold_back_tranche_3", "Hold back tranche 3", "Tranche 3 held back: evidence not accepted")],
            [..Chain("Open_budget", "Approve_milestone_1", "Pay_tranche_1", "Approve_milestone_2", "Pay_tranche_2", "Evidence_accepted", "Pay_tranche_3"),
             OnFail("Evidence_accepted", "Hold_back_tranche_3")]),

        new("revenue-split", "Revenue split", "Share a sale among three people by percentage, and confirm nothing is left over.",
            WorkflowComplexity.Intermediate, [],
            "A 1,000.00 sale is shared 60% creator, 30% editor, 10% platform.",
            ["Sale opened for 1,000.00", "600.00, 300.00 and 100.00 recorded as paid out", "Balance of 0.00 confirmed"],
            ["Edit the three amounts; they must add up to the sale or the last payout is refused.", "Add a payee by repeating a payout step."],
            ["ordered-steps", "single-next-step", "inputs-from-earlier-steps"],
            "Payouts run one after another. Percentages are worked out by you and typed as amounts; the engine does no arithmetic.",
            [Open("Open_sale", "Open the sale", "Sale 77", "100000", "Creates the ledger of money to share.", "Buyer"),
             Record("Pay_creator", "Pay the creator 60%", "run.Open_sale.loanId", "60000", "split-creator", "Records the creator's share.", "Sale", "Creator"),
             Record("Pay_editor", "Pay the editor 30%", "run.Open_sale.loanId", "30000", "split-editor", "Records the editor's share.", "Sale", "Editor"),
             Record("Pay_platform", "Pay the platform 10%", "run.Open_sale.loanId", "10000", "split-platform", "Records the platform's share.", "Sale", "Platform"),
             Balance("Check_balance", "upstream.Pay_platform.loanId"),
             Gate("Fully_shared", "Is everything shared out?", "Passes only when nothing is left over.", PaidInFull) with { IsTerminal = true }],
            Chain("Open_sale", "Pay_creator", "Pay_editor", "Pay_platform", "Check_balance", "Fully_shared")),

        new("escrow-confirmation", "Escrow released on confirmation", "Set an amount aside and pay it out only after delivery is confirmed.",
            WorkflowComplexity.Intermediate, [],
            "A buyer places 500.00 in escrow; the seller is paid once delivery is confirmed.",
            ["Escrow opened for 500.00", "Run waits for the delivery signal", "500.00 recorded as released to the seller"],
            ["Rename the signal id to match what your outside system sends.", "Add a gate after the wait to test the delivery details."],
            ["signal-wait", "single-next-step", "inputs-from-earlier-steps"],
            "No refund-on-timeout: a wait cannot race a deadline. The ledger records the escrow; real held funds need the Hold steps, which need operator-registered reserves.",
            [Open("Open_escrow", "Place funds in escrow", "Escrow 12", "50000", "Creates the escrow ledger.", "Buyer"),
             Pause("Wait_for_delivery", "Wait for delivery confirmation", "A signal named delivery-confirmed (use Send signal on the run).", new(WorkflowWait.Signal, "delivery-confirmed")),
             Record("Release_to_seller", "Release to the seller", "run.Open_escrow.loanId", "50000", "escrow-release", "Records the release.", "Escrow", "Seller"),
             Balance("Check_balance", "upstream.Release_to_seller.loanId") with { IsTerminal = true }],
            Chain("Open_escrow", "Wait_for_delivery", "Release_to_seller", "Check_balance")),

        new("contributor-payroll", "Contributor payroll with verification", "Pay contributors one by one; a failed verification holds that payment for review and stops the batch.",
            WorkflowComplexity.Advanced, [],
            "Three contributors are owed 300.00 each. The third has not passed verification.",
            ["Payroll opened for 900.00", "Contributors A and B verified and paid 300.00", "Contributor C held for review; 300.00 stays outstanding"],
            ["Set a verification value to true to pay that contributor.", "Put the contributor most likely to fail last: steps after a failure are skipped."],
            ["failure-needs-recovery-arm", "single-failure-arm", "skip-cascade", "ordered-steps"],
            "No loop over recipients: each contributor is its own pair of steps.",
            [Open("Open_payroll", "Open the payroll", "Payroll batch", "90000", "Creates the payroll ledger.", "Treasury"),
             Gate("Verify_A", "Contributor A verified?", "Passes only when the value is true.", "reads.verified == true", new() { ["verified"] = true }),
             Record("Pay_A", "Pay contributor A", "run.Open_payroll.loanId", "30000", "payroll-a", "Records A's payment.", "Treasury", "Contributor A"),
             Gate("Verify_B", "Contributor B verified?", "Passes only when the value is true.", "reads.verified == true", new() { ["verified"] = true }),
             Record("Pay_B", "Pay contributor B", "run.Open_payroll.loanId", "30000", "payroll-b", "Records B's payment.", "Treasury", "Contributor B"),
             Gate("Verify_C", "Contributor C verified?", "Passes only when the value is true.", "reads.verified == true", new() { ["verified"] = false }),
             Record("Pay_C", "Pay contributor C", "run.Open_payroll.loanId", "30000", "payroll-c", "Records C's payment.", "Treasury", "Contributor C") with { IsTerminal = true },
             Note("Hold_C_for_review", "Hold C's payment for review", "Contributor C held for review")],
            [..Chain("Open_payroll", "Verify_A", "Pay_A", "Verify_B", "Pay_B", "Verify_C", "Pay_C"), OnFail("Verify_C", "Hold_C_for_review")]),

        new("crowdfunding-threshold", "Crowdfunding with a goal", "Collect pledges against a goal; capture them if the goal is met, otherwise record that they are returned.",
            WorkflowComplexity.Advanced, [],
            "A campaign needs 1,000.00. Three backers pledge 400.00, 350.00 and 250.00.",
            ["Campaign opened with a 1,000.00 goal", "Pledges of 400.00, 350.00 and 250.00 recorded", "Goal met: campaign marked funded"],
            ["Lower a pledge to miss the goal and see the returned branch.", "Add pledge steps for more backers."],
            ["failure-needs-recovery-arm", "single-failure-arm", "inputs-from-earlier-steps", "ordered-steps"],
            "Pledges are ledger entries, not held funds, so nothing is physically returned; the miss branch records the decision.",
            [Open("Open_campaign", "Open the campaign", "Campaign goal", "100000", "Creates the goal ledger.", "Campaign"),
             Record("Pledge_1", "Record pledge 1", "run.Open_campaign.loanId", "40000", "pledge-1", "Adds pledge 1.", "Backer 1", "Campaign"),
             Record("Pledge_2", "Record pledge 2", "run.Open_campaign.loanId", "35000", "pledge-2", "Adds pledge 2.", "Backer 2", "Campaign"),
             Record("Pledge_3", "Record pledge 3", "run.Open_campaign.loanId", "25000", "pledge-3", "Adds pledge 3.", "Backer 3", "Campaign"),
             Balance("Check_balance", "upstream.Pledge_3.loanId"),
             Gate("Goal_met", "Is the goal met?", "Passes only when nothing is left to raise.", PaidInFull),
             Note("Mark_funded", "Mark the campaign funded", "Campaign funded: pledges captured"),
             Note("Mark_returned", "Mark pledges returned", "Goal missed: pledges returned")],
            [..Chain("Open_campaign", "Pledge_1", "Pledge_2", "Pledge_3", "Check_balance", "Goal_met", "Mark_funded"), OnFail("Goal_met", "Mark_returned")]),
    ]);

    private const string StallsReason = "Cannot be run yet: on this build a run of this length stops before its last step. Reported to the node operator.";

    private static IReadOnlyList<WorkflowTemplate> MarkUnavailable(IReadOnlyList<WorkflowTemplate> templates)
        => templates.Select(t => Stalling.Contains(t.Id) ? t with { Unavailable = StallsReason } : t).ToList();
}

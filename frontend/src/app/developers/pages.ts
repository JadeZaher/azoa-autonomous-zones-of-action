// The six developer pages, in reading order. See AGENTS.md in this directory.
export type DeveloperPage = {
  path: string
  label: string
  title: string
  description: string
  /** The one thing to do after reading: the next page, or a hand-off to the app. */
  next: { label: string; href: string; external?: boolean }
}

export const DEVELOPER_PAGES: readonly DeveloperPage[] = [
  {
    path: '/developers',
    label: 'Quickstart',
    title: 'Developer quickstart — AZOA',
    description:
      'Build, validate, publish and run your first AZOA workflow in five minutes: first in the builder, then from code with an API key on the test network.',
    next: { label: 'Read the concepts', href: '/developers/concepts' },
  },
  {
    path: '/developers/concepts',
    label: 'Concepts',
    title: 'Workflow concepts — AZOA',
    description:
      'What a workflow, a step, a connection and a run are, how steps pass results along, and what the engine deliberately does not do yet.',
    next: { label: 'See the rules', href: '/developers/rules' },
  },
  {
    path: '/developers/rules',
    label: 'Rules',
    title: 'Workflow rules — AZOA',
    description:
      'Every rule the publish check and the run engine enforce, with the message the server returns and how to fix it. Generated from the server rules.',
    next: { label: 'Walk through the templates', href: '/developers/templates' },
  },
  {
    path: '/developers/templates',
    label: 'Templates',
    title: 'Template walkthroughs — AZOA',
    description:
      'The built-in AZOA workflow templates, step by step: invoices, instalments, milestone payouts, revenue splits, escrow, payroll and crowdfunding.',
    next: { label: 'Build by prompt from your harness', href: '/developers/harness' },
  },
  {
    path: '/developers/harness',
    label: 'Harness',
    title: 'Build by prompt in your harness — AZOA',
    description:
      'Install the AZOA plugin in Claude Code or any coding harness, sign in from your own terminal, and build workflows from ready-to-paste prompts.',
    next: { label: 'Open the API reference', href: '/developers/api' },
  },
  {
    path: '/developers/api',
    label: 'API reference',
    title: 'API reference — AZOA',
    description:
      'The routes for authoring, validating, publishing and running workflows, and where to find the full interactive reference on your own server.',
    next: {
      label: 'Read the dApp developer guide',
      href: 'https://github.com/JadeZaher/azoa-autonomous-zones-of-action/blob/main/docs/DAPP-DEVELOPER-GUIDE.md',
      external: true,
    },
  },
]

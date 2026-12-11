import { describe, expect, it, vi } from 'vitest'
import {
  AZOA_WEBMCP_TOOL_NAMES,
  registerAzoaWebMcpTools,
  type AuthorizedJsonFetcher,
} from './webmcp'

describe('AZOA Browser WebMCP bridge', () => {
  it('unwraps AZOAResult envelopes, clamps outputs cleanly, validates actionId, and unregisters on cleanup', async () => {
    const registered = new Map<string, { execute: (args?: Record<string, unknown>) => Promise<unknown> }>()
    const modelContext = {
      registerTool: vi.fn((tool) => {
        registered.set(tool.name, tool)
      }),
      unregisterTool: vi.fn((name: string) => {
        registered.delete(name)
      }),
    }
    const fetcher = vi.fn(async (path: string) => {
      if (path.startsWith('/api/action/user/')) {
        return {
          isError: false,
          message: 'Loaded',
          result: [
            {
              id: '11111111-1111-1111-1111-111111111111',
              name: 'Sample Workflow',
              description: 'Desc',
              status: 'Active',
              isPublic: false,
              nodes: [{ secretNode: true }],
              createdDate: '2026-12-11T12:00:00Z',
            },
          ],
        }
      }
      if (path.endsWith('/runs')) {
        return {
          isError: false,
          message: 'Loaded',
          result: [
            {
              id: 'run-1',
              actionId: '11111111-1111-1111-1111-111111111111',
              status: 'Succeeded',
              definitionSnapshotJson: '{huge}',
              actingTenantId: null,
            },
            {
              id: 'run-tenant',
              actionId: '11111111-1111-1111-1111-111111111111',
              status: 'Failed',
              actingTenantId: 'tenant-99',
            },
          ],
        }
      }
      if (path === '/api/tenant/webhook-registration') {
        return {
          isError: false,
          result: { url: 'https://hooks.example.com/azoa', isActive: true },
        }
      }
      return { emailConfigured: true }
    })

    const cleanup = registerAzoaWebMcpTools(
      'user-123',
      modelContext,
      fetcher as unknown as AuthorizedJsonFetcher,
    )
    expect(Array.from(registered.keys())).toEqual([...AZOA_WEBMCP_TOOL_NAMES])

    const workflowsRes = (await registered.get('azoa_list_my_workflows')!.execute({ limit: 500 })) as {
      count: number
      workflows: Array<Record<string, unknown>>
    }
    expect(workflowsRes.count).toBe(1)
    expect(workflowsRes.workflows[0]).toMatchObject({
      actionId: '11111111-1111-1111-1111-111111111111',
      untrusted_server_text: { name: 'Sample Workflow', description: 'Desc' },
    })
    expect('nodes' in workflowsRes.workflows[0]).toBe(false)

    const runsRes = (await registered.get('azoa_list_my_runs')!.execute({})) as {
      count: number
      runs: Array<Record<string, unknown>>
    }
    expect(runsRes.count).toBe(1)
    expect(runsRes.runs[0].runId).toBe('run-1')
    expect('definitionSnapshotJson' in runsRes.runs[0]).toBe(false)

    await expect(
      registered.get('azoa_list_my_runs')!.execute({ actionId: 'not-a-uuid' }),
    ).rejects.toThrow('actionId must be a valid workflow UUID.')

    await registered.get('azoa_get_notification_channels')!.execute()
    expect(fetcher).toHaveBeenCalledWith('/api/notification-channels')

    const hookReg = await registered.get('azoa_get_webhook_registration')!.execute()
    expect(hookReg).toEqual({ url: 'https://hooks.example.com/azoa', isActive: true })

    cleanup()
    expect(registered.size).toBe(0)
  })

  it('no-ops cleanly when modelContext is absent', () => {
    const cleanup = registerAzoaWebMcpTools('user-123', null)
    expect(() => cleanup()).not.toThrow()
  })
})

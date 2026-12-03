import { expect, test } from '../support/fixtures'

/**
 * A brand-new member signs up, opens Workflows, picks the Starter template, runs it and reads the result.
 * Templates are seeded public actions, so an ordinary member needs no builder role.
 */
test('a new member picks a starter template, runs it, and sees what was recorded', async ({ page }) => {
  const suffix = Date.now().toString(36)
  await page.goto('/register')
  await page.getByLabel('Username').fill(`flow${suffix}`)
  await page.getByLabel('Email').fill(`flow-${suffix}@e2e.azoa.test`)
  await page.getByLabel('Password').fill(`Flow-${suffix}-Pass1`)
  await page.getByRole('button', { name: 'Create account' }).click()
  await expect(page).toHaveURL(/\/overview/)

  await page.goto('/actions')
  const card = page.getByRole('article', { name: 'Invoice and part payment' })
  await expect(card.getByText('Starter')).toBeVisible()
  await card.getByRole('button', { name: /Use template/ }).click()

  // The template records a ledger in the member's account, so the review asks for agreement first.
  await page.getByRole('checkbox', { name: /I agree to the changes listed above/ }).check()
  const run = page.getByRole('button', { name: 'Run this template' })
  await expect(run).toBeEnabled()
  await run.click()

  const result = page.getByRole('region', { name: 'Run result' })
  await expect(result.getByText('Finished')).toBeVisible({ timeout: 60_000 })
  // The payment step and the balance check each report what is still owed.
  await expect(result.getByText('Still owed: 70.00 USD')).toHaveCount(2)
  await expect(result.getByText('Check what is still owed')).toBeVisible()

  await page.getByRole('button', { name: 'All templates' }).click()
  await expect(page.getByRole('region', { name: 'Your runs' }).getByRole('button', { name: /Invoice and part payment/ })).toBeVisible()
})

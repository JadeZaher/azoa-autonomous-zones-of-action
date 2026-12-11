import * as React from 'react'
import { fireEvent, render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'

import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from './select'

function TestSelect(
  props: Omit<React.ComponentProps<typeof Select>, 'children'>
) {
  return (
    <Select {...props}>
      <SelectTrigger aria-label="Network">
        <SelectValue placeholder="Choose network" />
      </SelectTrigger>
      <SelectContent>
        <SelectItem value="devnet">Devnet</SelectItem>
        <SelectItem value="mainnet">Mainnet</SelectItem>
      </SelectContent>
    </Select>
  )
}

describe('Select', () => {
  it('links combobox trigger to its listbox via aria-controls and starts collapsed', () => {
    render(<TestSelect />)

    const trigger = screen.getByRole('combobox', { name: 'Network' })
    const controlsId = trigger.getAttribute('aria-controls')
    expect(controlsId).toBeTruthy()
    expect(trigger).toHaveAttribute('aria-haspopup', 'listbox')
    expect(trigger).toHaveAttribute('aria-expanded', 'false')

    const listbox = screen.getByRole('listbox', { hidden: true })
    expect(listbox).toHaveAttribute('id', controlsId!)
    expect(listbox).not.toBeVisible()
  })

  it('opens on click, selects an option via onValueChange, and collapses', () => {
    const onValueChange = vi.fn()
    render(<TestSelect onValueChange={onValueChange} />)

    const trigger = screen.getByRole('combobox', { name: 'Network' })
    fireEvent.click(trigger)
    expect(trigger).toHaveAttribute('aria-expanded', 'true')

    const listbox = screen.getByRole('listbox')
    expect(listbox).toBeVisible()

    const option = screen.getByRole('option', { name: 'Mainnet' })
    fireEvent.click(option)

    expect(onValueChange).toHaveBeenCalledWith('mainnet')
    expect(trigger).toHaveTextContent('Mainnet')
    expect(option).toHaveAttribute('aria-selected', 'true')
    expect(trigger).toHaveAttribute('aria-expanded', 'false')
  })

  it('closes an open listbox when Escape is pressed', () => {
    render(<TestSelect />)

    const trigger = screen.getByRole('combobox', { name: 'Network' })
    fireEvent.click(trigger)
    expect(trigger).toHaveAttribute('aria-expanded', 'true')

    fireEvent.keyDown(document, { key: 'Escape' })
    expect(trigger).toHaveAttribute('aria-expanded', 'false')
    expect(screen.getByRole('listbox', { hidden: true })).not.toBeVisible()
  })

  it('does not open when disabled', () => {
    render(<TestSelect disabled />)

    const trigger = screen.getByRole('combobox', { name: 'Network' })
    fireEvent.click(trigger)

    expect(trigger).toBeDisabled()
    expect(trigger).toHaveAttribute('aria-expanded', 'false')
    expect(screen.getByRole('listbox', { hidden: true })).not.toBeVisible()
  })
})

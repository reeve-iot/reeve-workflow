import { describe, expect, it } from 'vitest'
import { storedText } from './storedText.js'

describe('storedText', () => {
  it('shows nothing for an absent value', () => {
    expect(storedText(undefined)).toBe('')
    expect(storedText(null)).toBe('')
  })

  it('shows a scalar as it is written', () => {
    expect(storedText('abc')).toBe('abc')
    expect(storedText(12.5)).toBe('12.5')
    expect(storedText(false)).toBe('false')
    expect(storedText(10n)).toBe('10')
  })

  it('shows an object or an array as its JSON text', () => {
    expect(storedText({ Mode: 'none' })).toBe('{"Mode":"none"}')
    expect(storedText([1, 'a'])).toBe('[1,"a"]')
  })

  it('shows nothing for a value JSON cannot hold', () => {
    expect(storedText(() => 1)).toBe('')
  })
})

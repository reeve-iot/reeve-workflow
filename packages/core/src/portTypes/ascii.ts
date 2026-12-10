export const foldAsciiCase = (s: string): string =>
  s.replace(/[A-Z]/g, (c) => c.toLowerCase())

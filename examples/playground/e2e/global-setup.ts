import { startHarness } from './support/harness'

export default async function globalSetup(): Promise<void> {
  await startHarness()
}

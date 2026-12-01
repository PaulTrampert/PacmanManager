import type { APIResponse, Page } from "@playwright/test";
import { expect } from "./fixtures.ts";

/** RepoHost's API as the web host proxies it. */
const api = "/api/pacmanmanager/v1";

interface Job {
  id: string;
  state: "Pending" | "Running" | "Completed" | "Failed";
  error?: string;
  affectedEntities: { type: string; id: string }[];
}

/**
 * Waits for the job a publish's `202` carries to complete, then returns the id of the package it
 * names. The Worker publishes after the request has answered, so the package exists only once the
 * job has completed.
 */
export async function packageIdFromPublish(
  page: Page,
  published: APIResponse,
  timeoutMs = 90_000,
): Promise<string> {
  expect(published.status(), await published.text()).toBe(202);
  const { id } = (await published.json()) as Job;

  let job: Job | undefined;
  await expect
    .poll(
      async () => {
        const response = await page.request.get(`${api}/Jobs/${id}`);
        job = (await response.json()) as Job;
        return job.state;
      },
      { timeout: timeoutMs, message: `job ${id} did not finish` },
    )
    .toMatch(/^(Completed|Failed)$/);

  expect(job?.state, job?.error).toBe("Completed");
  const entity = job!.affectedEntities.find((e) => e.type === "Package");
  expect(entity, "the job names a package").toBeDefined();
  return entity!.id;
}

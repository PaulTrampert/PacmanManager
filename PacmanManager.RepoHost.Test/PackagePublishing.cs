using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using PacmanManager.Entities;
using PacmanManager.RepoHost.Models;
using Job = PacmanManager.RepoHost.Models.Job;

namespace PacmanManager.RepoHost.Test;

/// <summary>
/// Publishing a package through the containerized API, for the end-to-end tests: the request that
/// schedules the publish, and waiting for the job it returns to finish.
/// </summary>
/// <remarks>
/// A publish answers <c>202</c> as soon as its job is scheduled; the Worker publishes the package
/// afterwards. A test that checks what a publish did therefore waits for the job first.
/// </remarks>
internal static class PackagePublishing
{
    /// <summary>
    /// How the API's JSON is read: camelCase, with enums as strings.
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// How long a job is given to reach a final state before the test fails. Generous, since the
    /// Worker's first message also pays for Wolverine compiling its handler.
    /// </summary>
    private static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// How often a job is polled while waiting for it.
    /// </summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Sends <paramref name="content"/> to the publish route of <paramref name="repositoryId"/>.
    /// </summary>
    /// <param name="client">The client to send it as.</param>
    /// <param name="repositoryId">The repository to publish into.</param>
    /// <param name="content">The package file's bytes.</param>
    /// <returns>The response, unread.</returns>
    public static Task<HttpResponseMessage> PostPackageAsync(HttpClient client, Guid repositoryId, byte[] content)
    {
        var body = new ByteArrayContent(content);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return client.PostAsync($"/api/v1/repositories/{repositoryId}/packages", body);
    }

    /// <summary>
    /// Reads the job a <c>202</c> carries.
    /// </summary>
    /// <param name="response">The publish route's response.</param>
    /// <returns>The job.</returns>
    public static async Task<Job> ReadJobAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<Job>(JsonOptions))!;

    /// <summary>
    /// Polls <c>GET /api/v1/Jobs/{id}</c> until the job is <c>Completed</c> or <c>Failed</c>.
    /// </summary>
    /// <param name="client">A client signed in as the user who scheduled the job.</param>
    /// <param name="jobId">The job.</param>
    /// <returns>The job in its final state.</returns>
    public static async Task<Job> WaitForJobAsync(HttpClient client, Guid jobId)
    {
        var deadline = DateTime.UtcNow + JobTimeout;
        while (true)
        {
            var job = await client.GetFromJsonAsync<Job>($"/api/v1/Jobs/{jobId}", JsonOptions);
            if (job!.State is JobState.Completed or JobState.Failed)
            {
                return job;
            }

            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Job {jobId} was still {job.State} after {JobTimeout}.");
            }

            await Task.Delay(PollInterval);
        }
    }

    /// <summary>
    /// Publishes <paramref name="content"/>, requiring a <c>202</c>, and waits for its job to finish.
    /// </summary>
    /// <param name="client">The client to publish as.</param>
    /// <param name="repositoryId">The repository to publish into.</param>
    /// <param name="content">The package file's bytes.</param>
    /// <returns>The job in its final state.</returns>
    public static async Task<Job> PublishAndWaitAsync(HttpClient client, Guid repositoryId, byte[] content)
    {
        var response = await PostPackageAsync(client, repositoryId, content);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            $"Publishing to {repositoryId} was not accepted: {await response.Content.ReadAsStringAsync()}");

        return await WaitForJobAsync(client, (await ReadJobAsync(response)).Id);
    }

    /// <summary>
    /// Publishes <paramref name="content"/>, requiring its job to complete, and reads back the package
    /// the job names.
    /// </summary>
    /// <param name="client">The client to publish as.</param>
    /// <param name="repositoryId">The repository to publish into.</param>
    /// <param name="content">The package file's bytes.</param>
    /// <returns>The published package.</returns>
    public static async Task<Package> PublishPackageAsync(HttpClient client, Guid repositoryId, byte[] content)
    {
        var job = await PublishAndWaitAsync(client, repositoryId, content);
        Assert.That(job.State, Is.EqualTo(JobState.Completed), $"The publish job failed: {job.Error}");

        var packageId = job.AffectedEntities.Single(e => e.Type == JobEntityType.Package).Id;
        return (await client.GetFromJsonAsync<Package>($"/api/v1/packages/{packageId}", JsonOptions))!;
    }
}

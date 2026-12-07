using System.Text.Json;
using Microsoft.Playwright;

internal static class WorkspaceUiSmoke
{
    // Serve the production bundle and synthetic API responses entirely inside Playwright.
    public static async Task RunAsync(string root)
    {
        var dist = Path.Combine(root, "src", "JobFlow.Web", "dist", "jobflow-web", "browser");
        if (!File.Exists(Path.Combine(dist, "index.html")))
            throw new InvalidOperationException("Build JobFlow.Web before running --workspace-ui.");

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = 1440, Height = 900 } });
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        var failServices = true;
        var pullResponse = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var records = new Dictionary<string, object>
        {
            ["profiles"] = new[] { new { id = "a", name = "Первый" }, new { id = "b", name = "Второй" } },
            ["vacancies"] = new[] { new { id = "v", title = "Тестовая вакансия", employer = "Тест" } },
            ["applications"] = new[] { new { id = "r", candidateProfileId = "a", vacancyId = "v", state = "ReadyForReview", isTest = true } },
            ["workflows"] = new[] { new { id = "w", candidateProfileId = "a", name = "Тестовый workflow" } },
            ["integrations"] = new object[] {
                new { id = "mail", candidateProfileId = "a", name = "Тестовая почта", kind = "gmail", enabled = true },
                new { id = "sheet", candidateProfileId = "a", jobPlatformId = "p", name = "Тестовый журнал",
                    kind = "google-sheets", enabled = true, importConfirmed = true }
            },
            ["tasks"] = new[] { new { id = "mail-task", candidateProfileId = "a", name = "Проверка почты" } },
            ["runs"] = new[] {
                new { id = "mail-run", scheduledTaskId = "mail-task", message = "Почта проверена" },
                new { id = "unrelated-run", scheduledTaskId = "other", message = "Другой запуск" } },
            ["workflow-runs"] = new[] { new { id = "run", candidateProfileId = "a", workflowDefinitionId = "w",
                status = "Succeeded", createdAt = "2026-01-01T12:00:00", @checked = 1, prepared = 1, submitted = 0 } }
        };
        await page.RouteAsync("**/*", async route =>
        {
            var url = new Uri(route.Request.Url);
            if (url.Host == "workspace.test" && route.Request.Method == "POST")
            {
                if (url.AbsolutePath == "/api/integrations/mail/pull")
                {
                    await pullResponse.Task;
                    await route.FulfillAsync(new() { Status = 202, ContentType = "application/json",
                        Body = """{"queued":true,"taskId":"mail-task"}""" });
                    return;
                }
                if (url.AbsolutePath == "/api/integrations/sheet/sheets/preview")
                {
                    await route.FulfillAsync(new() { Status = 400, ContentType = "application/json",
                        Body = """{"error":"Google rejected authorization. Check client settings or reconnect."}""" });
                    return;
                }
            }
            if (url.Host != "workspace.test" || route.Request.Method != "GET")
            {
                errors.Add($"Unexpected request: {route.Request.Method} {url.AbsolutePath}");
                await route.AbortAsync();
                return;
            }
            if (!url.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
            {
                var name = url.AbsolutePath == "/" ? "index.html" : Path.GetFileName(url.AbsolutePath);
                await route.FulfillAsync(new() { Path = Path.Combine(dist, name) });
                return;
            }
            var key = url.AbsolutePath[5..];
            await route.FulfillAsync(new()
            {
                Status = key == "services" && failServices ? 503 : 200,
                ContentType = "application/json",
                Body = JsonSerializer.Serialize(records.GetValueOrDefault(key, Array.Empty<object>()))
            });
        });

        await page.GotoAsync("http://workspace.test");
        await page.Locator(".notice.warning").Filter(new() { HasText = "Службы" }).WaitForAsync();
        await page.GetByRole(AriaRole.Link, new() { NameRegex = new("Тестовая вакансия") }).WaitForAsync();
        await page.GotoAsync("http://workspace.test/#services");
        await page.GetByText("Данные раздела не получены.", new() { Exact = true }).WaitForAsync();
        failServices = false;
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = "Обновить", Exact = true });
        await refresh.ClickAsync();
        await page.Locator(".notice.warning").WaitForAsync(new() { State = WaitForSelectorState.Hidden });
        await page.GetByRole(AriaRole.Heading, new() { Name = "Здесь пока нет записей" }).WaitForAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Обзор", Exact = true }).ClickAsync();

        await page.GetByRole(AriaRole.Button, new() { NameRegex = new("Проверить материалы.*1") }).ClickAsync();
        await page.Locator("tbody tr").Filter(new() { HasText = "Тестовая вакансия" }).WaitForAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Обзор", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Link, new() { NameRegex = new("Тестовый workflow") }).ClickAsync();
        await page.Locator(".run-details summary").ClickAsync();
        var profile = page.GetByLabel("Рабочий профиль");
        await profile.SelectOptionAsync("b");
        await page.WaitForURLAsync("**/#workflow-runs");
        await refresh.ClickAsync();
        await refresh.WaitForAsync();
        if (await profile.InputValueAsync() != "b" || await page.Locator(".related-record").CountAsync() != 0)
            throw new InvalidOperationException("Refreshing restored the previous profile or focused record.");

        await page.GetByRole(AriaRole.Button, new() { Name = "Обзор", Exact = true }).ClickAsync();
        await page.GetByText("Нет откликов, требующих решения.", new() { Exact = true }).WaitForAsync();
        await profile.SelectOptionAsync("a");
        await page.SetViewportSizeAsync(390, 844);
        await page.GetByRole(AriaRole.Button, new() { Name = "Все отклики" }).ClickAsync();
        await page.Locator(".application-list-table tbody tr").WaitForAsync();
        if (await page.EvaluateAsync<bool>("document.documentElement.scrollWidth > innerWidth"))
            throw new InvalidOperationException("Application list overflows the mobile viewport.");

        // An actual reply still belongs in the queue after closure. A view alone is not a reply.
        records["applications"] = new[] {
            new { id = "closed", candidateProfileId = "a", vacancyId = "v", state = "Closed", responseStatus = "Invitation" },
            new { id = "viewed", candidateProfileId = "a", vacancyId = "v", state = "Submitted", responseStatus = "Viewed" }
        };
        var theme = page.GetByLabel("Тема оформления");
        await theme.SelectOptionAsync("dark");
        await page.ReloadAsync();
        var replies = page.GetByRole(AriaRole.Button, new() { NameRegex = new("Есть ответ.*1") });
        await replies.ClickAsync();
        await page.Locator(".job-queue tbody tr").GetByText("Приглашение").WaitForAsync();
        if (await page.Locator(".job-queue tbody tr").CountAsync() != 1 || await theme.InputValueAsync() != "dark")
            throw new InvalidOperationException("Reply queue or persisted theme is incorrect.");
        await page.GotoAsync("http://workspace.test/#vacancies");
        await page.Locator(".vacancy-entry summary").PressAsync("Enter");
        await page.Locator(".vacancy-entry[open]").GetByRole(AriaRole.Heading, new() { Name = "О вакансии" }).WaitForAsync();

        var paused = new { id = "paused", state = "AwaitingHumanAction", candidateProfileId = "a", vacancyId = "v" };
        records["applications"] = new object[] { paused, new { id = "done", state = "Submitted", candidateProfileId = "a", vacancyId = "v" } };
        records["applications/paused"] = new { application = paused, vacancy = new { title = "Тестовая вакансия" },
            humanAction = new { token = "test", reason = "Нужна проверка" }, allowedTransitions = Array.Empty<string>(), history = Array.Empty<object>() };
        records["applications/paused/browser-draft/handoff"] = new { live = true };
        records["notifications"] = new[] {
            new { id = "n1", relatedId = "paused", applicationId = "paused", candidateProfileId = "a", title = "Нужна помощь", kind = "HumanAction" },
            new { id = "n2", relatedId = "done", applicationId = "done", candidateProfileId = "a", title = "Старое одобрение", kind = "Approval" },
            new { id = "n3", relatedId = "paused", applicationId = "paused", candidateProfileId = "a", title = "Для сведения", kind = "Information" }
        };
        await page.GotoAsync("http://workspace.test/#notifications");
        var action = page.Locator(".notification-action");
        await action.WaitForAsync(); // Strict locator: only the actionable notification gets a link.
        await action.ClickAsync();
        await page.WaitForFunctionAsync("document.activeElement?.id === 'human-action-title'");
        await page.GetByRole(AriaRole.Button, new() { Name = "Открыть вкладку" }).WaitForAsync();

        await page.GotoAsync("http://workspace.test/#integrations");
        var sheet = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Тестовый журнал" });
        var export = sheet.GetByRole(AriaRole.Button, new() { Name = "Экспорт в Sheets" });
        await export.ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Экспорт в Google Sheets" });
        await dialog.WaitForAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Предпросмотр", Exact = true }).ClickAsync();
        await dialog.GetByRole(AriaRole.Alert).Filter(new() { HasText = "Google отклонил доступ" }).WaitForAsync();
        if (await page.Locator(".action-fallback").IsVisibleAsync())
            throw new InvalidOperationException("The same error appeared both inside and outside the dialog.");
        await page.Keyboard.PressAsync("Escape");
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Hidden });
        if (!await export.EvaluateAsync<bool>("el => el === el.ownerDocument.activeElement"))
            throw new InvalidOperationException("Closing the dialog did not return focus to its trigger.");

        await page.SetViewportSizeAsync(1440, 900);
        var mail = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Тестовая почта" });
        await mail.GetByRole(AriaRole.Button, new() { Name = "Прочитать источник" }).ClickAsync();
        try { await mail.Locator(".action-feedback[data-state=pending]").WaitForAsync(); }
        finally { pullResponse.TrySetResult(true); }
        var queueStatus = mail.Locator(".action-feedback[data-state=queued]");
        await queueStatus.GetByRole(AriaRole.Link, new() { Name = "Запуски этого задания" }).ClickAsync();
        await page.GetByText("Почта проверена", new() { Exact = true }).WaitForAsync();
        if (await page.GetByText("Другой запуск", new() { Exact = true }).CountAsync() != 0)
            throw new InvalidOperationException("A queued action's link did not filter the run history by its task.");

        if (errors.Count > 0) throw new InvalidOperationException(string.Join("\n", errors));
        Console.WriteLine("PASS: workspace drill-down, mobile dialog and focus return, scoped errors and pending states, linked run history; no external requests or writes.");
    }
}

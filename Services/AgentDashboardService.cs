using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NextHorizon.Data;
using NextHorizon.Models.Agent;
using NextHorizon.Models.HelpCenter;
using NextHorizon.Models.QA;

namespace NextHorizon.Services;

public sealed class AgentDashboardService : IAgentDashboardService
{
    private const string QueueWelcomeMessage = "Thank you for reaching out regarding your concern. An agent will be assigned to you shortly. There are currently 3 people ahead of you in the queue.";
    private const string WaitingReplyMessage = "An agent will assist you shortly.";
    private static readonly TimeSpan MaxSaneAht = TimeSpan.FromHours(8);
    private static readonly string[] QuestionScoreOrder =
    [
        "accuracy_q1",
        "accuracy_q2",
        "accuracy_q3",
        "tone_q1",
        "tone_q2",
        "tone_q3",
        "resolution_q1",
        "resolution_q2",
        "resolution_q3"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ApplicationDbContext _dbContext;

    public AgentDashboardService(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<AgentDashboardResponse> GetDashboardAsync(int agentUserId, CancellationToken cancellationToken)
    {
        var nowUtc = DateTime.UtcNow;
        var monthStartUtc = new DateTime(nowUtc.Year, nowUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var nextMonthStartUtc = monthStartUtc.AddMonths(1);
        var nowLocal = DateTime.Now;
        var acwMonthStartLocal = new DateTime(nowLocal.Year, nowLocal.Month, 1, 0, 0, 0, DateTimeKind.Local);
        var nextAcwMonthStartLocal = acwMonthStartLocal.AddMonths(1);
        var resolvedFaqs = await _dbContext.SupportFaqRecords
            .AsNoTracking()
            .Where(item => item.AgentId == agentUserId
                && item.Status == "Resolved"
                && item.EndTime != null)
            .Select(item => new AgentResolvedTicketSeed(
                item.Id,
                item.UserType,
                item.EndTime!.Value))
            .ToListAsync(cancellationToken);

        var agentName = await LoadAgentNameAsync(agentUserId, cancellationToken) ?? $"Agent {agentUserId}";
        var averageAcwSeconds = await ResolveAverageAcwSecondsAsync(agentUserId, acwMonthStartLocal, nextAcwMonthStartLocal, cancellationToken);
        var acwAvailable = true;
        var acwLabel = averageAcwSeconds.HasValue
            ? FormatDuration(averageAcwSeconds.Value)
            : "0mins 0secs";
        var averageAcwSecondsValue = averageAcwSeconds ?? 0;
        var monthlyAcwLookup = await LoadMonthlyAcwLookupAsync(agentUserId, cancellationToken);
        var currentMonthQaRanking = await _dbContext.AgentRankings
            .AsNoTracking()
            .FirstOrDefaultAsync(
                item => item.AgentUserId == agentUserId
                    && item.PeriodStartUtc == monthStartUtc
                    && item.MetricType == AgentRankingMetricType.QaScore,
                cancellationToken);
        var qaRankPosition = currentMonthQaRanking?.RankPosition;
        var rankedAgentCount = currentMonthQaRanking?.RankedAgentCount ?? 0;
        var qaRankLabel = BuildRankLabel(qaRankPosition, rankedAgentCount);
        var currentMonthAhtRanking = await _dbContext.AgentRankings
            .AsNoTracking()
            .FirstOrDefaultAsync(
                item => item.AgentUserId == agentUserId
                    && item.PeriodStartUtc == monthStartUtc
                    && item.MetricType == AgentRankingMetricType.AverageHandlingTime,
                cancellationToken);
        var ahtRankPosition = currentMonthAhtRanking?.RankPosition;
        var ahtRankedAgentCount = currentMonthAhtRanking?.RankedAgentCount ?? 0;
        var ahtRankLabel = BuildRankLabel(ahtRankPosition, ahtRankedAgentCount);
        var resolvedSupportFaqIds = resolvedFaqs
            .Select(item => item.SupportFaqId)
            .Distinct()
            .ToArray();
        var resolvedReviews = resolvedSupportFaqIds.Length == 0
            ? new List<QaReview>()
            : await _dbContext.QaReviews
                .AsNoTracking()
                .Where(item => resolvedSupportFaqIds.Contains(item.SupportFaqId))
                .ToListAsync(cancellationToken);
        var resolvedReviewBySupportFaqId = resolvedReviews
            .GroupBy(item => item.SupportFaqId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(item => item.UpdatedAtUtc)
                    .ThenByDescending(item => item.QaReviewId)
                    .First());
        var resolvedSessionsBySupportFaqId = await LoadLatestSessionsBySupportFaqIdAsync(resolvedSupportFaqIds, cancellationToken);
        var resolvedConsumers = await LoadConsumersAsync(resolvedSessionsBySupportFaqId, cancellationToken);
        var resolvedTickets = resolvedFaqs
            .Select(item =>
            {
                resolvedSessionsBySupportFaqId.TryGetValue(item.SupportFaqId, out var session);
                var customerName = ResolveCustomerName(session, resolvedConsumers);
                var concernSourceLabel = ResolveConcernSourceLabel(item.UserType);
                var resolvedAtLabel = item.ResolvedAtUtc.ToString("MMM dd, yyyy hh:mm tt");
                var isReviewed = resolvedReviewBySupportFaqId.TryGetValue(item.SupportFaqId, out var review);
                var reviewerName = isReviewed ? ResolveReviewerName(review!.ReviewerName) : "Not reviewed yet";
                var reviewStateLabel = isReviewed ? "Reviewed" : "Not reviewed";
                var overallPercent = isReviewed ? Math.Round((double)review!.OverallPercent, 1) : 0d;

                return new AgentDashboardResolvedTicketItem(
                    item.SupportFaqId,
                    agentName,
                    customerName,
                    concernSourceLabel,
                    reviewerName,
                    reviewStateLabel,
                    resolvedAtLabel,
                    item.ResolvedAtUtc.ToString("yyyy-MM-dd"),
                    isReviewed,
                    overallPercent,
                    BuildResolvedSearchText(item.SupportFaqId, agentName, customerName, concernSourceLabel, reviewerName, reviewStateLabel, resolvedAtLabel, overallPercent));
            })
            .OrderByDescending(item => item.ResolvedAtDate)
            .ThenByDescending(item => item.SupportFaqId)
            .ToList();

        var reviews = await _dbContext.QaReviews
            .AsNoTracking()
            .OrderByDescending(item => item.UpdatedAtUtc)
            .ToListAsync(cancellationToken);

        if (reviews.Count == 0)
        {
            return EmptyResponse(
                agentName,
                monthStartUtc,
                acwLabel,
                BuildMonthScorecards(
                    agentName,
                    monthStartUtc,
                    Array.Empty<AgentDashboardTicketSeed>(),
                    monthlyAcwLookup,
                    Array.Empty<AgentRanking>(),
                    Array.Empty<AgentRanking>()),
                acwAvailable,
                qaRankPosition,
                rankedAgentCount,
                qaRankLabel,
                ahtRankPosition,
                ahtRankedAgentCount,
                ahtRankLabel,
                resolvedTickets);
        }

        var reviewFaqIds = reviews
            .Select(item => item.SupportFaqId)
            .Distinct()
            .ToArray();

        var faqById = await _dbContext.SupportFaqRecords
            .AsNoTracking()
            .Where(item => reviewFaqIds.Contains(item.Id)
                && item.AgentId == agentUserId
                && item.Status == "Resolved"
                && item.EndTime != null)
            .ToDictionaryAsync(item => item.Id, cancellationToken);

        var agentReviews = reviews
            .Where(item => faqById.ContainsKey(item.SupportFaqId))
            .ToList();

        if (agentReviews.Count == 0)
        {
            return EmptyResponse(
                agentName,
                monthStartUtc,
                acwLabel,
                BuildMonthScorecards(
                    agentName,
                    monthStartUtc,
                    Array.Empty<AgentDashboardTicketSeed>(),
                    monthlyAcwLookup,
                    await LoadRankingsAsync(agentUserId, AgentRankingMetricType.QaScore, cancellationToken),
                    await LoadRankingsAsync(agentUserId, AgentRankingMetricType.AverageHandlingTime, cancellationToken)),
                acwAvailable,
                qaRankPosition,
                rankedAgentCount,
                qaRankLabel,
                ahtRankPosition,
                ahtRankedAgentCount,
                ahtRankLabel,
                resolvedTickets);
        }

        var supportFaqIds = agentReviews
            .Select(item => item.SupportFaqId)
            .Distinct()
            .ToArray();

        var latestSessionsBySupportFaqId = await LoadLatestSessionsBySupportFaqIdAsync(supportFaqIds, cancellationToken);
        var consumers = await LoadConsumersAsync(latestSessionsBySupportFaqId, cancellationToken);
        var meaningfulMessagesBySupportFaqId = await LoadMeaningfulMessagesBySupportFaqIdAsync(supportFaqIds, cancellationToken);
        var categoryPointsByReviewId = await LoadCategoryPointsByReviewIdAsync(
            agentReviews.Select(item => item.QaReviewId).Distinct().ToArray(),
            cancellationToken);
        var categorySummaryLabelByReviewId = await LoadCategorySummaryLabelByReviewIdAsync(
            agentReviews.Select(item => item.QaReviewId).Distinct().ToArray(),
            cancellationToken);

        var tickets = agentReviews
            .Select(review =>
            {
                var faq = faqById[review.SupportFaqId];
                latestSessionsBySupportFaqId.TryGetValue(review.SupportFaqId, out var session);
                meaningfulMessagesBySupportFaqId.TryGetValue(review.SupportFaqId, out var ticketMessages);

                var customerName = ResolveCustomerName(session, consumers);
                var concernSourceLabel = ResolveConcernSourceLabel(faq.UserType);
                var handlingSeconds = ResolveHandlingSeconds(faq, ticketMessages);
                var ratedAtUtc = review.CreatedAtUtc;
                var resolvedAtUtc = faq.EndTime ?? faq.CreatedAt;
                var reviewerName = ResolveReviewerName(review.ReviewerName);
                var scoreBreakdown = ResolveCategoryPoints(review, categoryPointsByReviewId);
                var categorySummaryLabel = categorySummaryLabelByReviewId.TryGetValue(review.QaReviewId, out var dbCategorySummaryLabel)
                    ? dbCategorySummaryLabel
                    : BuildFallbackCategorySummaryLabel(scoreBreakdown);

                return new AgentDashboardTicketSeed(
                    review.SupportFaqId,
                    agentName,
                    customerName,
                    concernSourceLabel,
                    reviewerName,
                    ratedAtUtc,
                    resolvedAtUtc,
                    scoreBreakdown.AccuracyPoints,
                    scoreBreakdown.TonePoints,
                    scoreBreakdown.ResolutionPoints,
                    Math.Round((double)review.OverallPercent, 1),
                    categorySummaryLabel,
                    handlingSeconds,
                    faq.StartTime,
                    faq.EndTime);
            })
            .OrderByDescending(item => item.RatedAtUtc)
            .ThenByDescending(item => item.SupportFaqId)
            .ToList();
        var reviewBySupportFaqId = agentReviews
            .GroupBy(item => item.SupportFaqId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(item => item.UpdatedAtUtc)
                    .ThenByDescending(item => item.QaReviewId)
                    .First());
        var ticketBySupportFaqId = tickets
            .GroupBy(item => item.SupportFaqId)
            .ToDictionary(group => group.Key, group => group.First());
        var acwRecords = await ResolveAcwRecordsAsync(
            agentUserId,
            acwMonthStartLocal,
            nextAcwMonthStartLocal,
            reviewBySupportFaqId,
            ticketBySupportFaqId,
            cancellationToken);

        var currentMonthTickets = tickets
            .Where(item => item.RatedAtUtc >= monthStartUtc && item.RatedAtUtc < nextMonthStartUtc)
            .ToList();
        var qaRankings = await LoadRankingsAsync(agentUserId, AgentRankingMetricType.QaScore, cancellationToken);
        var ahtRankings = await LoadRankingsAsync(agentUserId, AgentRankingMetricType.AverageHandlingTime, cancellationToken);
        var monthScorecards = BuildMonthScorecards(
            agentName,
            monthStartUtc,
            tickets,
            monthlyAcwLookup,
            qaRankings,
            ahtRankings);

        var qaScorePercent = currentMonthTickets.Count == 0
            ? 0
            : Math.Round(currentMonthTickets.Average(item => item.OverallPercent), 1);
        var reviewedResolvedCount = await (
            from review in _dbContext.QaReviews.AsNoTracking()
            join supportFaq in _dbContext.SupportFaqRecords.AsNoTracking()
                on review.SupportFaqId equals supportFaq.Id
            where supportFaq.AgentId == agentUserId
                && review.CreatedAtUtc >= monthStartUtc
                && review.CreatedAtUtc < nextMonthStartUtc
                && supportFaq.Status == "Resolved"
                && supportFaq.EndTime != null
            select review.SupportFaqId)
            .Distinct()
            .CountAsync(cancellationToken);
        var totalResolvedCount = await _dbContext.SupportFaqRecords
            .AsNoTracking()
            .Where(item =>
                item.AgentId == agentUserId
                && item.Status == "Resolved"
                && item.EndTime != null
                && item.EndTime >= monthStartUtc
                && item.EndTime < nextMonthStartUtc)
            .CountAsync(cancellationToken);
        var qaReviewedResolvedLabel = $"{reviewedResolvedCount}/{totalResolvedCount} reviewed this month";

        var monthHandlingDurations = currentMonthTickets
            .Where(item => item.HandlingSeconds > 0)
            .Select(item => item.HandlingSeconds)
            .ToList();

        var averageHandlingSeconds = monthHandlingDurations.Count == 0
            ? 0
            : (int)Math.Round(monthHandlingDurations.Average(), MidpointRounding.AwayFromZero);

        var lastUpdatedUtc = agentReviews
            .Select(item => item.UpdatedAtUtc)
            .DefaultIfEmpty(monthStartUtc)
            .Max();

        var responseItems = tickets
            .Select(item => new AgentDashboardTicketItem(
                item.SupportFaqId,
                item.AgentName,
                item.CustomerName,
                item.ConcernSourceLabel,
                item.ReviewerName,
                item.RatedAtUtc.ToString("MMM dd, yyyy"),
                item.RatedAtUtc.ToString("yyyy-MM-dd"),
                item.CategorySummaryLabel,
                item.OverallPercent,
                item.HandlingSeconds,
                FormatDuration(item.HandlingSeconds),
                item.StartTimeUtc?.ToLocalTime().ToString("hh:mm tt") ?? "N/A",
                item.EndTimeUtc?.ToLocalTime().ToString("hh:mm tt") ?? "N/A",
                BuildSearchText(item)))
            .ToList();

        return new AgentDashboardResponse(
            agentName,
            monthStartUtc.ToString("MMMM yyyy"),
            qaScorePercent,
            $"{qaScorePercent:0.0}%",
            qaReviewedResolvedLabel,
            qaRankPosition,
            rankedAgentCount,
            qaRankLabel,
            averageHandlingSeconds,
            FormatDuration(averageHandlingSeconds),
            averageAcwSecondsValue,
            ahtRankPosition,
            ahtRankedAgentCount,
            ahtRankLabel,
            lastUpdatedUtc == monthStartUtc && agentReviews.Count == 0
                ? "No updates yet"
                : lastUpdatedUtc.ToLocalTime().ToString("MMMM dd, yyyy 'at' hh:mm tt"),
            acwLabel,
            acwAvailable,
            monthScorecards,
            responseItems,
            resolvedTickets,
            acwRecords);
    }

    public async Task<AgentDashboardTicketDetail?> GetTicketDetailAsync(int agentUserId, int supportFaqId, CancellationToken cancellationToken)
    {
        var faq = await _dbContext.SupportFaqRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == supportFaqId
                && item.AgentId == agentUserId
                && item.Status == "Resolved"
                && item.EndTime != null, cancellationToken);

        if (faq is null)
        {
            return null;
        }

        var review = await _dbContext.QaReviews
            .AsNoTracking()
            .Include(item => item.QuestionScores)
            .FirstOrDefaultAsync(item => item.SupportFaqId == supportFaqId, cancellationToken);

        var agentName = await LoadAgentNameAsync(agentUserId, cancellationToken) ?? $"Agent {agentUserId}";
        var latestSession = await _dbContext.LiveAgentSessions
            .AsNoTracking()
            .Where(item => item.SupportFaqId == supportFaqId)
            .OrderByDescending(item => item.UpdatedAt)
            .ThenByDescending(item => item.LiveAgentSessionId)
            .FirstOrDefaultAsync(cancellationToken);

        ConsumerRef? consumer = null;
        if (latestSession?.ConsumerId is int consumerId)
        {
            consumer = await _dbContext.Set<ConsumerRef>()
                .AsNoTracking()
                .FirstOrDefaultAsync(item => item.ConsumerId == consumerId, cancellationToken);
        }

        var allMessages = await _dbContext.SupportMessages
            .AsNoTracking()
            .Where(item => item.ConversationId == supportFaqId)
            .OrderBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .ToListAsync(cancellationToken);
        var customerName = ResolveCustomerName(consumer);
        var concernSourceLabel = ResolveConcernSourceLabel(faq.UserType);

        var meaningfulMessages = allMessages
            .Where(item => !IsSystemQueueMessage(item.MessageText))
            .ToList();

        var handlingSeconds = ResolveHandlingSeconds(faq, meaningfulMessages);
        var inlineComments = review is null
            ? new Dictionary<string, IReadOnlyList<AgentDashboardInlineComment>>(StringComparer.Ordinal)
            : ParseInlineComments(review.InlineCommentsJson);
        var feedback = review is null
            ? null
            : await _dbContext.AgentReviewFeedbackEntries
                .AsNoTracking()
                .FirstOrDefaultAsync(item => item.SupportFaqId == supportFaqId && item.AgentUserId == agentUserId, cancellationToken);

        var messageItems = allMessages
            .Select(item => new AgentDashboardConversationMessage(
                item.Id.ToString(),
                ResolveSenderCssClass(item.SenderRole),
                ResolveSenderDisplayName(item, customerName, agentName),
                item.CreatedAt.ToLocalTime().ToString("MMM dd, yyyy hh:mm tt"),
                item.MessageText,
                inlineComments.TryGetValue(item.Id.ToString(), out var comments)
                    ? comments
                    : Array.Empty<AgentDashboardInlineComment>()))
            .ToList();

        if (messageItems.Count == 0 && !string.IsNullOrWhiteSpace(faq.Question))
        {
            messageItems.Add(new AgentDashboardConversationMessage(
                "question",
                "user",
                customerName,
                faq.CreatedAt.ToLocalTime().ToString("MMM dd, yyyy hh:mm tt"),
                faq.Question,
                Array.Empty<AgentDashboardInlineComment>()));
        }

        var questionScores = review is null
            ? new List<AgentDashboardQuestionScore>()
            : await BuildQuestionScoresAsync(review, cancellationToken);
        var categoryCards = review is null
            ? new List<AgentDashboardCategoryCard>()
            : await BuildCategoryCardsAsync(review, cancellationToken);
        var isReviewed = review is not null;
        var ticketScoreBreakdown = review is null
            ? ScoreBreakdown.Empty
            : ResolveCategoryPoints(
                review,
                await LoadCategoryPointsByReviewIdAsync([review.QaReviewId], cancellationToken));

        return new AgentDashboardTicketDetail(
            supportFaqId,
            agentName,
            customerName,
            concernSourceLabel,
            isReviewed ? ResolveReviewerName(review!.ReviewerName) : "Not reviewed yet",
            isReviewed,
            isReviewed ? "Reviewed" : "Pending QA review",
            (faq.EndTime ?? faq.CreatedAt).ToLocalTime().ToString("MMM dd, yyyy"),
            isReviewed ? review!.CreatedAtUtc.ToLocalTime().ToString("MMM dd, yyyy") : "Pending QA review",
            isReviewed ? review!.UpdatedAtUtc.ToLocalTime().ToString("MMMM dd, yyyy 'at' hh:mm tt") : "Not reviewed yet",
            isReviewed
                ? string.IsNullOrWhiteSpace(review!.Notes) ? "No QA notes were recorded for this review." : review.Notes.Trim()
                : "This resolved ticket is still pending QA review.",
            ticketScoreBreakdown.AccuracyPoints,
            ticketScoreBreakdown.TonePoints,
            ticketScoreBreakdown.ResolutionPoints,
            isReviewed ? Math.Round((double)review!.OverallPercent, 1) : 0,
            handlingSeconds,
            FormatDuration(handlingSeconds),
            faq.StartTime?.ToLocalTime().ToString("hh:mm tt") ?? "N/A",
            faq.EndTime?.ToLocalTime().ToString("hh:mm tt") ?? "N/A",
            feedback?.Notes ?? string.Empty,
            isReviewed && feedback?.Acknowledged == true,
            isReviewed ? FormatAcknowledgedLabel(feedback?.AcknowledgedAtUtc, feedback?.Acknowledged ?? false) : "Not available until reviewed",
            categoryCards,
            questionScores,
            messageItems);
    }

    public async Task<AgentDashboardMutationResponse> SaveNotesAsync(int agentUserId, int supportFaqId, string? notes, CancellationToken cancellationToken)
    {
        var normalizedNotes = (notes ?? string.Empty).Trim();
        if (normalizedNotes.Length > 4000)
        {
            return MutationFailure("Agent notes exceed the maximum length.");
        }

        var feedback = await GetOrCreateFeedbackAsync(agentUserId, supportFaqId, cancellationToken);
        if (feedback is null)
        {
            return MutationFailure("Reviewed ticket not found for this agent.");
        }

        feedback.Notes = normalizedNotes;
        feedback.UpdatedAtUtc = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync(cancellationToken);
        return MutationSuccess("Agent notes saved.", feedback);
    }

    public async Task<AgentDashboardMutationResponse> AcknowledgeAsync(int agentUserId, int supportFaqId, CancellationToken cancellationToken)
    {
        var feedback = await GetOrCreateFeedbackAsync(agentUserId, supportFaqId, cancellationToken);
        if (feedback is null)
        {
            return MutationFailure("Reviewed ticket not found for this agent.");
        }

        if (!feedback.Acknowledged)
        {
            feedback.Acknowledged = true;
            feedback.AcknowledgedAtUtc = DateTime.UtcNow;
            feedback.UpdatedAtUtc = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        return MutationSuccess("QA review acknowledged.", feedback);
    }

    private async Task<Dictionary<int, LiveAgentSession>> LoadLatestSessionsBySupportFaqIdAsync(int[] supportFaqIds, CancellationToken cancellationToken)
    {
        var latestSessions = await _dbContext.LiveAgentSessions
            .AsNoTracking()
            .Where(item => supportFaqIds.Contains(item.SupportFaqId))
            .ToListAsync(cancellationToken);

        return latestSessions
            .GroupBy(item => item.SupportFaqId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(item => item.UpdatedAt)
                    .ThenByDescending(item => item.LiveAgentSessionId)
                    .First());
    }

    private async Task<Dictionary<int, ConsumerRef>> LoadConsumersAsync(
        IReadOnlyDictionary<int, LiveAgentSession> latestSessionsBySupportFaqId,
        CancellationToken cancellationToken)
    {
        var consumerIds = latestSessionsBySupportFaqId.Values
            .Where(item => item.ConsumerId.HasValue)
            .Select(item => item.ConsumerId!.Value)
            .Distinct()
            .ToArray();

        return consumerIds.Length == 0
            ? new Dictionary<int, ConsumerRef>()
            : await _dbContext.Set<ConsumerRef>()
                .AsNoTracking()
                .Where(item => consumerIds.Contains(item.ConsumerId))
                .ToDictionaryAsync(item => item.ConsumerId, cancellationToken);
    }

    private async Task<Dictionary<int, List<SupportMessage>>> LoadMeaningfulMessagesBySupportFaqIdAsync(int[] supportFaqIds, CancellationToken cancellationToken)
    {
        var messagesBySupportFaqId = await _dbContext.SupportMessages
            .AsNoTracking()
            .Where(item => supportFaqIds.Contains(item.ConversationId))
            .OrderBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .ToListAsync(cancellationToken);

        return messagesBySupportFaqId
            .Where(item => !IsSystemQueueMessage(item.MessageText))
            .GroupBy(item => item.ConversationId)
            .ToDictionary(group => group.Key, group => group.ToList());
    }

    private async Task<string?> LoadAgentNameAsync(int agentUserId, CancellationToken cancellationToken)
    {
        var connection = _dbContext.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;

        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT UserID, AgentName, AgentStatus
                FROM dbo.Agents
                WHERE UserID = @UserID
                  AND UserID IS NOT NULL
                """;

            var parameter = command.CreateParameter();
            parameter.ParameterName = "@UserID";
            parameter.Value = agentUserId;
            command.Parameters.Add(parameter);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var rows = new List<AgentNameSeed>();
            var userIdOrdinal = reader.GetOrdinal("UserID");
            var agentNameOrdinal = reader.GetOrdinal("AgentName");
            var agentStatusOrdinal = reader.GetOrdinal("AgentStatus");

            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new AgentNameSeed(
                    reader.GetInt32(userIdOrdinal),
                    reader.IsDBNull(agentNameOrdinal) ? null : reader.GetString(agentNameOrdinal),
                    reader.IsDBNull(agentStatusOrdinal) ? null : reader.GetString(agentStatusOrdinal)));
            }

            var availableName = rows
                .Where(item => string.Equals(item.AgentStatus, "available", StringComparison.OrdinalIgnoreCase))
                .Select(item => item.AgentName)
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));

            if (!string.IsNullOrWhiteSpace(availableName))
            {
                return availableName.Trim();
            }

            var anyName = rows
                .Select(item => item.AgentName)
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));

            return string.IsNullOrWhiteSpace(anyName) ? null : anyName.Trim();
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    private async Task<int?> ResolveAverageAcwSecondsAsync(
        int agentUserId,
        DateTime monthStartLocal,
        DateTime nextMonthStartLocal,
        CancellationToken cancellationToken)
    {
        var acwRows = await _dbContext.SupportAgents
            .AsNoTracking()
            .Where(item => item.UserId == agentUserId)
            .Select(item => new { item.ACWStartTime, item.ACWEndTime })
            .ToListAsync(cancellationToken);

        var validDurations = acwRows
            .Where(item =>
                item.ACWStartTime.HasValue
                && item.ACWEndTime.HasValue
                && item.ACWEndTime.Value > item.ACWStartTime.Value
                && item.ACWEndTime.Value >= monthStartLocal
                && item.ACWEndTime.Value < nextMonthStartLocal)
            .Select(item => (int)Math.Round((item.ACWEndTime!.Value - item.ACWStartTime!.Value).TotalSeconds, MidpointRounding.AwayFromZero))
            .Where(totalSeconds => totalSeconds > 0)
            .ToList();

        if (validDurations.Count == 0)
        {
            return null;
        }

        return (int)Math.Round(validDurations.Average(), MidpointRounding.AwayFromZero);
    }

    private async Task<IReadOnlyDictionary<DateTime, MonthlyAcwSummary>> LoadMonthlyAcwLookupAsync(int agentUserId, CancellationToken cancellationToken)
    {
        var acwRows = await _dbContext.SupportAgents
            .AsNoTracking()
            .Where(item =>
                item.UserId == agentUserId
                && item.ACWStartTime.HasValue
                && item.ACWEndTime.HasValue
                && item.ACWEndTime.Value > item.ACWStartTime.Value)
            .Select(item => new { item.ACWStartTime, item.ACWEndTime })
            .ToListAsync(cancellationToken);

        return acwRows
            .Select(item =>
            {
                var endLocal = item.ACWEndTime!.Value;
                var startLocal = item.ACWStartTime!.Value;
                var seconds = (int)Math.Round((endLocal - startLocal).TotalSeconds, MidpointRounding.AwayFromZero);
                return new
                {
                    MonthStartUtc = new DateTime(endLocal.Year, endLocal.Month, 1, 0, 0, 0, DateTimeKind.Utc),
                    Seconds = seconds,
                    EndLocal = endLocal
                };
            })
            .Where(item => item.Seconds > 0)
            .GroupBy(item => item.MonthStartUtc)
            .ToDictionary(
                group => group.Key,
                group => new MonthlyAcwSummary(
                    (int)Math.Round(group.Average(item => item.Seconds), MidpointRounding.AwayFromZero),
                    group.Max(item => item.EndLocal).ToUniversalTime()));
    }

    private async Task<IReadOnlyList<AgentRanking>> LoadRankingsAsync(
        int agentUserId,
        AgentRankingMetricType metricType,
        CancellationToken cancellationToken)
    {
        return await _dbContext.AgentRankings
            .AsNoTracking()
            .Where(item => item.AgentUserId == agentUserId && item.MetricType == metricType)
            .OrderByDescending(item => item.PeriodStartUtc)
            .ToListAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<AgentDashboardAcwItem>> ResolveAcwRecordsAsync(
        int agentUserId,
        DateTime monthStartLocal,
        DateTime nextMonthStartLocal,
        IReadOnlyDictionary<int, QaReview> reviewBySupportFaqId,
        IReadOnlyDictionary<int, AgentDashboardTicketSeed> ticketBySupportFaqId,
        CancellationToken cancellationToken)
    {
        var agentRows = await _dbContext.SupportAgents
            .AsNoTracking()
            .Where(item =>
                item.UserId == agentUserId
                && item.ConversationId.HasValue
                && item.ACWStartTime.HasValue
                && item.ACWEndTime.HasValue)
            .OrderByDescending(item => item.ACWEndTime)
            .ThenByDescending(item => item.ChatId)
            .ToListAsync(cancellationToken);

        var records = new List<AgentDashboardAcwItem>();

        foreach (var row in agentRows)
        {
            if (!row.ConversationId.HasValue || !row.ACWStartTime.HasValue || !row.ACWEndTime.HasValue)
            {
                continue;
            }

            var supportFaqId = row.ConversationId.Value;
            var isRated = reviewBySupportFaqId.TryGetValue(supportFaqId, out var review);
            var canViewDetails = isRated;
            ticketBySupportFaqId.TryGetValue(supportFaqId, out var ticket);

            var acwStartLocal = row.ACWStartTime.Value;
            var acwEndLocal = row.ACWEndTime.Value;
            if (acwEndLocal <= acwStartLocal)
            {
                continue;
            }

            if (acwEndLocal < monthStartLocal || acwEndLocal >= nextMonthStartLocal)
            {
                continue;
            }

            var acwSeconds = (int)Math.Round((acwEndLocal - acwStartLocal).TotalSeconds, MidpointRounding.AwayFromZero);
            if (acwSeconds <= 0)
            {
                continue;
            }

            var resolvedAgentName = !string.IsNullOrWhiteSpace(row.AgentName)
                ? row.AgentName.Trim()
                : ticket?.AgentName ?? $"Agent {agentUserId}";
            var resolvedCustomerName = !string.IsNullOrWhiteSpace(row.ClientName)
                ? row.ClientName.Trim()
                : ticket?.CustomerName ?? "Unknown Customer";
            var concernSourceLabel = ticket?.ConcernSourceLabel ?? "Customer";
            var resolvedCategory = string.IsNullOrWhiteSpace(row.Category) ? "N/A" : row.Category.Trim();
            var resolvedChatStatus = string.IsNullOrWhiteSpace(row.ChatStatus) ? "N/A" : row.ChatStatus.Trim();
            var resolvedPreviewQuestion = string.IsNullOrWhiteSpace(row.PreviewQuestion) ? "N/A" : row.PreviewQuestion.Trim();
            var reviewerName = isRated && review is not null
                ? ResolveReviewerName(review.ReviewerName)
                : "Not rated yet";
            var ratingLabel = isRated ? "Rated" : "Not rated yet";
            var acwLabel = FormatDuration(acwSeconds);
            var acwStartLabel = acwStartLocal.ToString("hh:mm tt");
            var acwEndLabel = acwEndLocal.ToString("hh:mm tt");
            var acwEndDate = acwEndLocal.ToString("yyyy-MM-dd");
            var overallPercent = isRated && review is not null
                ? Math.Round((double)review.OverallPercent, 1)
                : 0;
            var searchText = BuildAcwSearchText(
                supportFaqId,
                resolvedAgentName,
                resolvedCustomerName,
                concernSourceLabel,
                reviewerName,
                ratingLabel,
                resolvedCategory,
                resolvedChatStatus,
                resolvedPreviewQuestion,
                acwStartLabel,
                acwEndLabel,
                acwLabel,
                acwEndLocal);

            records.Add(new AgentDashboardAcwItem(
                supportFaqId,
                resolvedAgentName,
                resolvedCustomerName,
                concernSourceLabel,
                reviewerName,
                isRated,
                canViewDetails,
                ratingLabel,
                resolvedCategory,
                resolvedChatStatus,
                resolvedPreviewQuestion,
                acwStartLabel,
                acwEndLabel,
                acwEndDate,
                acwSeconds,
                acwLabel,
                overallPercent,
                searchText));
        }

        return records;
    }

    private static AgentDashboardResponse EmptyResponse(
        string agentName,
        DateTime monthStartUtc,
        string acwLabel,
        IReadOnlyList<AgentDashboardMonthScorecard> monthScorecards,
        bool acwAvailable,
        int? qaRankPosition,
        int rankedAgentCount,
        string qaRankLabel,
        int? ahtRankPosition,
        int ahtRankedAgentCount,
        string ahtRankLabel,
        IReadOnlyList<AgentDashboardResolvedTicketItem> resolvedTickets)
    {
        return new AgentDashboardResponse(
            agentName,
            monthStartUtc.ToString("MMMM yyyy"),
            0,
            "0.0%",
            "0/0 reviewed this month",
            qaRankPosition,
            rankedAgentCount,
            qaRankLabel,
            0,
            "0mins 0secs",
            0,
            ahtRankPosition,
            ahtRankedAgentCount,
            ahtRankLabel,
            "No updates yet",
            acwLabel,
            acwAvailable,
            monthScorecards,
            Array.Empty<AgentDashboardTicketItem>(),
            resolvedTickets,
            Array.Empty<AgentDashboardAcwItem>());
    }

    private static IReadOnlyList<AgentDashboardMonthScorecard> BuildMonthScorecards(
        string agentName,
        DateTime currentMonthStartUtc,
        IReadOnlyList<AgentDashboardTicketSeed> tickets,
        IReadOnlyDictionary<DateTime, MonthlyAcwSummary> monthlyAcwLookup,
        IReadOnlyList<AgentRanking> qaRankings,
        IReadOnlyList<AgentRanking> ahtRankings)
    {
        var ticketGroups = tickets
            .GroupBy(item => new DateTime(item.RatedAtUtc.Year, item.RatedAtUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc))
            .ToDictionary(group => group.Key, group => group.ToList());
        var qaRankingLookup = qaRankings.ToDictionary(item => item.PeriodStartUtc, item => item);
        var ahtRankingLookup = ahtRankings.ToDictionary(item => item.PeriodStartUtc, item => item);

        var monthKeys = ticketGroups.Keys
            .Concat(monthlyAcwLookup.Keys)
            .Concat(qaRankingLookup.Keys)
            .Concat(ahtRankingLookup.Keys)
            .Append(currentMonthStartUtc)
            .Distinct()
            .OrderByDescending(item => item)
            .ToList();

        return monthKeys
            .Select(monthKey =>
            {
                ticketGroups.TryGetValue(monthKey, out var monthTickets);
                qaRankingLookup.TryGetValue(monthKey, out var qaRanking);
                ahtRankingLookup.TryGetValue(monthKey, out var ahtRanking);
                monthlyAcwLookup.TryGetValue(monthKey, out var acwSummary);

                var hasQaData = monthTickets is { Count: > 0 };
                var qaScorePercent = hasQaData
                    ? Math.Round(monthTickets!.Average(item => item.OverallPercent), 1)
                    : 0;

                var monthHandlingDurations = monthTickets is null
                    ? Array.Empty<int>()
                    : monthTickets
                        .Where(item => item.HandlingSeconds > 0)
                        .Select(item => item.HandlingSeconds)
                        .ToArray();

                var hasAhtData = monthHandlingDurations.Length > 0;
                var averageHandlingSeconds = hasAhtData
                    ? (int)Math.Round(monthHandlingDurations.Average(), MidpointRounding.AwayFromZero)
                    : 0;

                var hasAcwData = acwSummary is not null && acwSummary.AverageSeconds > 0;
                var updatedCandidates = new List<DateTime>();
                if (monthTickets is { Count: > 0 })
                {
                    updatedCandidates.Add(monthTickets.Max(item => item.RatedAtUtc));
                }
                if (qaRanking is not null)
                {
                    updatedCandidates.Add(qaRanking.UpdatedAtUtc);
                }
                if (ahtRanking is not null)
                {
                    updatedCandidates.Add(ahtRanking.UpdatedAtUtc);
                }
                if (acwSummary is not null)
                {
                    updatedCandidates.Add(acwSummary.LastUpdatedUtc);
                }

                var monthLabel = monthKey.ToString("MMMM yyyy");
                var lastUpdatedLabel = updatedCandidates.Count == 0
                    ? "No updates yet"
                    : updatedCandidates.Max().ToLocalTime().ToString("MMMM dd, yyyy 'at' hh:mm tt");

                return new AgentDashboardMonthScorecard(
                    monthKey.ToString("yyyy-MM"),
                    monthLabel,
                    hasQaData ? $"{qaScorePercent:0.0}%" : "No data",
                    qaRanking is null ? "Rank: Not ranked yet" : BuildRankLabel(qaRanking.RankPosition, qaRanking.RankedAgentCount),
                    averageHandlingSeconds,
                    hasAhtData ? FormatDuration(averageHandlingSeconds) : "No data",
                    ahtRanking is null ? "Rank: Not ranked yet" : BuildRankLabel(ahtRanking.RankPosition, ahtRanking.RankedAgentCount),
                    hasAcwData ? acwSummary!.AverageSeconds : 0,
                    hasAcwData ? FormatDuration(acwSummary!.AverageSeconds) : "No data",
                    lastUpdatedLabel,
                    hasQaData,
                    hasAhtData,
                    hasAcwData);
            })
            .ToList();
    }

    private static int ResolveHandlingSeconds(SupportFaqRecord faq, IReadOnlyList<SupportMessage>? messages)
    {
        if (faq.StartTime.HasValue && faq.EndTime.HasValue && faq.EndTime > faq.StartTime)
        {
            var timestampSpanSeconds = (int)Math.Round((faq.EndTime.Value - faq.StartTime.Value).TotalSeconds, MidpointRounding.AwayFromZero);
            if (timestampSpanSeconds > 0 && timestampSpanSeconds <= (int)MaxSaneAht.TotalSeconds)
            {
                return timestampSpanSeconds;
            }
        }

        if (faq.DurationMinutes > 0 && faq.DurationMinutes <= (int)MaxSaneAht.TotalMinutes)
        {
            return faq.DurationMinutes * 60;
        }

        if (messages is { Count: > 1 })
        {
            var firstMessageAt = messages[0].CreatedAt;
            var lastMessageAt = messages[^1].CreatedAt;
            if (lastMessageAt > firstMessageAt)
            {
                var messageSpanSeconds = (int)Math.Round((lastMessageAt - firstMessageAt).TotalSeconds, MidpointRounding.AwayFromZero);
                if (messageSpanSeconds > 0 && messageSpanSeconds <= (int)MaxSaneAht.TotalSeconds)
                {
                    return messageSpanSeconds;
                }
            }
        }

        return 0;
    }

    private static string FormatDuration(int totalSeconds)
    {
        if (totalSeconds <= 0)
        {
            return "0mins 0secs";
        }

        var duration = TimeSpan.FromSeconds(totalSeconds);
        var hours = (int)duration.TotalHours;
        var minutes = duration.Minutes;
        var seconds = duration.Seconds;

        var minuteLabel = minutes == 1 ? "min" : "mins";
        var secondLabel = seconds == 1 ? "sec" : "secs";

        if (hours <= 0)
        {
            return $"{minutes}{minuteLabel} {seconds}{secondLabel}";
        }

        var hourLabel = hours == 1 ? "hr" : "hrs";
        return $"{hours}{hourLabel} {minutes}{minuteLabel} {seconds}{secondLabel}";
    }

    private static string ResolveCustomerName(LiveAgentSession? session, IReadOnlyDictionary<int, ConsumerRef> consumers)
    {
        if (session?.ConsumerId is not int consumerId || !consumers.TryGetValue(consumerId, out var consumer))
        {
            return "Unknown Customer";
        }

        return ResolveCustomerName(consumer);
    }

    private static string ResolveCustomerName(ConsumerRef? consumer)
    {
        if (consumer is null)
        {
            return "Unknown Customer";
        }

        var parts = new[] { consumer.FirstName, consumer.MiddleName, consumer.LastName }
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .Select(part => part!.Trim())
            .ToArray();

        if (parts.Length > 0)
        {
            return string.Join(' ', parts);
        }

        return string.IsNullOrWhiteSpace(consumer.Username) ? "Unknown Customer" : consumer.Username.Trim();
    }

    private static string ResolveConcernSourceLabel(string? userType)
    {
        var normalizedUserType = userType?.Trim() ?? string.Empty;
        if (string.Equals(normalizedUserType, "Seller", StringComparison.OrdinalIgnoreCase))
        {
            return "Seller";
        }

        if (string.Equals(normalizedUserType, "Consumer", StringComparison.OrdinalIgnoreCase))
        {
            return "Consumer";
        }

        return "Customer";
    }

    private static string ResolveSenderDisplayName(SupportMessage message, string customerName, string agentName)
    {
        if (string.Equals(message.SenderRole, "Consumer", StringComparison.OrdinalIgnoreCase))
        {
            return customerName;
        }

        if (string.Equals(message.SenderRole, "Seller", StringComparison.OrdinalIgnoreCase))
        {
            return "Seller";
        }

        if (string.Equals(message.SenderRole, "Support Agent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(message.SenderRole, "Agent", StringComparison.OrdinalIgnoreCase))
        {
            return message.SenderId == 0 ? "Support" : $"Agent {agentName}";
        }

        return message.SenderId == 0 ? "Support" : $"Agent {agentName}";
    }

    private static string ResolveSenderCssClass(string? senderRole)
    {
        if (string.Equals(senderRole, "Consumer", StringComparison.OrdinalIgnoreCase)
            || string.Equals(senderRole, "Seller", StringComparison.OrdinalIgnoreCase))
        {
            return "user";
        }

        return "agent";
    }

    private static string ResolveReviewerName(string? reviewerName)
    {
        return string.IsNullOrWhiteSpace(reviewerName) ? "QA Reviewer" : reviewerName.Trim();
    }

    private async Task<AgentReviewFeedback?> GetOrCreateFeedbackAsync(int agentUserId, int supportFaqId, CancellationToken cancellationToken)
    {
        var reviewExists = await _dbContext.QaReviews
            .AsNoTracking()
            .AnyAsync(item => item.SupportFaqId == supportFaqId, cancellationToken);
        if (!reviewExists)
        {
            return null;
        }

        var faq = await _dbContext.SupportFaqRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == supportFaqId
                && item.AgentId == agentUserId
                && item.Status == "Resolved"
                && item.EndTime != null, cancellationToken);
        if (faq is null)
        {
            return null;
        }

        var feedback = await _dbContext.AgentReviewFeedbackEntries
            .FirstOrDefaultAsync(item => item.SupportFaqId == supportFaqId && item.AgentUserId == agentUserId, cancellationToken);

        if (feedback is not null)
        {
            return feedback;
        }

        feedback = new AgentReviewFeedback
        {
            SupportFaqId = supportFaqId,
            AgentUserId = agentUserId,
            Notes = string.Empty,
            Acknowledged = false,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        _dbContext.AgentReviewFeedbackEntries.Add(feedback);
        return feedback;
    }

    private static AgentDashboardMutationResponse MutationFailure(string message)
    {
        return new AgentDashboardMutationResponse(false, message, string.Empty, false, "Not acknowledged");
    }

    private static AgentDashboardMutationResponse MutationSuccess(string message, AgentReviewFeedback feedback)
    {
        return new AgentDashboardMutationResponse(
            true,
            message,
            feedback.Notes,
            feedback.Acknowledged,
            FormatAcknowledgedLabel(feedback.AcknowledgedAtUtc, feedback.Acknowledged));
    }

    private static string FormatAcknowledgedLabel(DateTime? acknowledgedAtUtc, bool acknowledged)
    {
        if (!acknowledged)
        {
            return "Not acknowledged";
        }

        return acknowledgedAtUtc.HasValue
            ? acknowledgedAtUtc.Value.ToLocalTime().ToString("Acknowledged on MMMM dd, yyyy 'at' hh:mm tt")
            : "Acknowledged";
    }

    private static string BuildRankLabel(int? rankPosition, int rankedAgentCount)
    {
        if (!rankPosition.HasValue || rankPosition.Value <= 0 || rankedAgentCount <= 0)
        {
            return "Rank: Not ranked yet";
        }

        return $"Rank: #{rankPosition.Value} of {rankedAgentCount}";
    }

    private static string BuildSearchText(AgentDashboardTicketSeed item)
    {
        return string.Join(
            ' ',
            item.SupportFaqId,
            item.AgentName,
            item.CustomerName,
            item.ReviewerName,
            item.RatedAtUtc.ToString("MMM dd, yyyy"),
            item.OverallPercent.ToString("0.0"),
            item.CategorySummaryLabel)
            .ToLowerInvariant();
    }

    private static string BuildFallbackCategorySummaryLabel(ScoreBreakdown scoreBreakdown)
    {
        var parts = new List<string>();
        if (scoreBreakdown.AccuracyPoints > 0)
        {
            parts.Add($"Accuracy {scoreBreakdown.AccuracyPoints:0.0}");
        }

        if (scoreBreakdown.TonePoints > 0)
        {
            parts.Add($"Tone/Empathy {scoreBreakdown.TonePoints:0.0}");
        }

        if (scoreBreakdown.ResolutionPoints > 0)
        {
            parts.Add($"Resolution {scoreBreakdown.ResolutionPoints:0.0}");
        }

        return parts.Count == 0
            ? "No category scores recorded"
            : string.Join(" • ", parts);
    }

    private static string BuildResolvedSearchText(
        int supportFaqId,
        string agentName,
        string customerName,
        string concernSourceLabel,
        string reviewerName,
        string reviewStateLabel,
        string resolvedAtLabel,
        double overallPercent)
    {
        return string.Join(
                ' ',
                supportFaqId,
                agentName,
                customerName,
                concernSourceLabel,
                reviewerName,
                reviewStateLabel,
                resolvedAtLabel,
                overallPercent > 0 ? overallPercent.ToString("0.0") : string.Empty)
            .ToLowerInvariant();
    }

    private static string BuildAcwSearchText(
        int supportFaqId,
        string agentName,
        string customerName,
        string concernSourceLabel,
        string reviewerName,
        string ratingLabel,
        string category,
        string chatStatus,
        string previewQuestion,
        string acwStartLabel,
        string acwEndLabel,
        string acwLabel,
        DateTime acwEndLocal)
    {
        return string.Join(
                ' ',
                supportFaqId,
                agentName,
                customerName,
                concernSourceLabel,
                reviewerName,
                ratingLabel,
                category,
                chatStatus,
                previewQuestion,
                acwStartLabel,
                acwEndLabel,
                acwLabel,
                acwEndLocal.ToString("MMM dd, yyyy"))
            .ToLowerInvariant();
    }

    private async Task<IReadOnlyDictionary<int, ScoreBreakdown>> LoadCategoryPointsByReviewIdAsync(
        IReadOnlyCollection<int> reviewIds,
        CancellationToken cancellationToken)
    {
        if (reviewIds.Count == 0)
        {
            return new Dictionary<int, ScoreBreakdown>();
        }

        var categoryScores = await _dbContext.QaReviewCategoryScores
            .AsNoTracking()
            .Where(item => reviewIds.Contains(item.QaReviewId))
            .OrderBy(item => item.DisplayOrder)
            .ThenBy(item => item.QaReviewCategoryScoreId)
            .ToListAsync(cancellationToken);

        return categoryScores
            .GroupBy(item => item.QaReviewId)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var accuracyPoints = 0d;
                    var tonePoints = 0d;
                    var resolutionPoints = 0d;

                    foreach (var item in group)
                    {
                        var weightedPoints = Math.Round((double)item.WeightedPoints, 1);
                        switch (NormalizeCategoryName(item.CategoryNameSnapshot))
                        {
                            case "accuracy":
                                accuracyPoints = weightedPoints;
                                break;
                            case "tone":
                            case "empathy":
                                tonePoints = weightedPoints;
                                break;
                            case "resolution":
                                resolutionPoints = weightedPoints;
                                break;
                        }
                    }

                    return new ScoreBreakdown(accuracyPoints, tonePoints, resolutionPoints);
                });
    }

    private async Task<IReadOnlyDictionary<int, string>> LoadCategorySummaryLabelByReviewIdAsync(
        IReadOnlyCollection<int> reviewIds,
        CancellationToken cancellationToken)
    {
        if (reviewIds.Count == 0)
        {
            return new Dictionary<int, string>();
        }

        var categoryScores = await _dbContext.QaReviewCategoryScores
            .AsNoTracking()
            .Where(item => reviewIds.Contains(item.QaReviewId))
            .OrderBy(item => item.DisplayOrder)
            .ThenBy(item => item.QaReviewCategoryScoreId)
            .ToListAsync(cancellationToken);

        return categoryScores
            .GroupBy(item => item.QaReviewId)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var parts = group
                        .Select(item =>
                        {
                            var categoryTitle = string.IsNullOrWhiteSpace(item.CategoryNameSnapshot)
                                ? "Category"
                                : item.CategoryNameSnapshot.Trim();
                            var weightedPoints = Math.Round((double)item.WeightedPoints, 1);
                            return $"{categoryTitle} {weightedPoints:0.0}";
                        })
                        .ToList();

                    return parts.Count == 0
                        ? "No category scores recorded"
                        : string.Join(" • ", parts);
                });
    }

    private async Task<List<AgentDashboardCategoryCard>> BuildCategoryCardsAsync(QaReview review, CancellationToken cancellationToken)
    {
        var categoryScores = await _dbContext.QaReviewCategoryScores
            .AsNoTracking()
            .Where(item => item.QaReviewId == review.QaReviewId)
            .OrderBy(item => item.DisplayOrder)
            .ThenBy(item => item.QaReviewCategoryScoreId)
            .ToListAsync(cancellationToken);

        if (categoryScores.Count > 0)
        {
            return categoryScores
                .Select(item => new AgentDashboardCategoryCard(
                    string.IsNullOrWhiteSpace(item.CategoryNameSnapshot) ? "Category" : item.CategoryNameSnapshot.Trim(),
                    Math.Round((double)item.WeightPercentSnapshot, 1),
                    Math.Round((double)item.WeightedPoints, 1),
                    item.DisplayOrder))
                .ToList();
        }

        var scoreBreakdown = ResolveCategoryPoints(
            review,
            await LoadCategoryPointsByReviewIdAsync([review.QaReviewId], cancellationToken));

        return new List<AgentDashboardCategoryCard>
        {
            new("Accuracy", 35d, scoreBreakdown.AccuracyPoints, 1),
            new("Tone / Empathy", 35d, scoreBreakdown.TonePoints, 2),
            new("Resolution", 30d, scoreBreakdown.ResolutionPoints, 3)
        }
        .Where(item => item.ScorePoints > 0)
        .ToList();
    }

    private static ScoreBreakdown ResolveCategoryPoints(
        QaReview review,
        IReadOnlyDictionary<int, ScoreBreakdown> categoryPointsByReviewId)
    {
        if (categoryPointsByReviewId.TryGetValue(review.QaReviewId, out var scoreBreakdown))
        {
            return scoreBreakdown;
        }

        if (review.QuestionScores.Count == 0)
        {
            return ScoreBreakdown.Empty;
        }

        var groupedScores = review.QuestionScores
            .GroupBy(item => ResolveCategoryTitle(item.CategoryNameSnapshot, item.QuestionKey), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => NormalizeCategoryName(group.Key),
                group =>
                {
                    var averageScore = group.Average(item => item.Score);
                    var weightPercent = ResolveCategoryWeightPercent(group.First().CategoryNameSnapshot, group.First().QuestionKey);
                    return Math.Round((averageScore / 5d) * weightPercent, 1);
                },
                StringComparer.OrdinalIgnoreCase);

        groupedScores.TryGetValue("accuracy", out var accuracyPoints);
        groupedScores.TryGetValue("tone", out var tonePoints);
        if (tonePoints <= 0d)
        {
            groupedScores.TryGetValue("empathy", out tonePoints);
        }
        groupedScores.TryGetValue("resolution", out var resolutionPoints);

        return new ScoreBreakdown(accuracyPoints, tonePoints, resolutionPoints);
    }

    private async Task<List<AgentDashboardQuestionScore>> BuildQuestionScoresAsync(QaReview review, CancellationToken cancellationToken)
    {
        var reviewScores = review.QuestionScores
            .OrderBy(item => Array.IndexOf(QuestionScoreOrder, item.QuestionKey))
            .ThenBy(item => item.QaReviewQuestionScoreId)
            .ToList();

        // Load category weights if template exists
        var categoryWeightLookup = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (review.QaEvaluationTemplateId.HasValue)
        {
            var categories = await _dbContext.QaEvaluationCategories
                .AsNoTracking()
                .Where(item => item.QaEvaluationTemplateId == review.QaEvaluationTemplateId.Value)
                .ToListAsync(cancellationToken);

            foreach (var category in categories)
            {
                categoryWeightLookup[category.Name] = Math.Round((double)category.WeightPercent, 2);
            }
        }

        // Group by CategoryNameSnapshot
        var groupedByCategory = reviewScores
            .GroupBy(item => item.CategoryNameSnapshot ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => ResolveCategoryDisplayOrder(group.Key, group.First().QuestionKey))
            .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new List<AgentDashboardQuestionScore>();

        foreach (var categoryGroup in groupedByCategory)
        {
            var categoryName = categoryGroup.Key;
            var categoryKey = BuildCategoryKey(categoryName);
            var categoryWeightPercent = categoryWeightLookup.TryGetValue(categoryName, out var weight) ? weight : ResolveCategoryWeightPercent(categoryName, categoryGroup.First().QuestionKey);
            var categoryDisplayOrder = ResolveCategoryDisplayOrder(categoryName, categoryGroup.First().QuestionKey);

            var questionsInCategory = categoryGroup
                .OrderBy(item => ResolveQuestionDisplayOrder(item.QuestionKey, item.QaReviewQuestionScoreId))
                .ThenBy(item => item.QuestionKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var item in questionsInCategory)
            {
                var questionText = string.IsNullOrWhiteSpace(item.QuestionTextSnapshot)
                    ? ResolveFallbackQuestionText(item.QuestionKey)
                    : item.QuestionTextSnapshot.Trim();

                result.Add(new AgentDashboardQuestionScore(
                    questionText,
                    item.Score,
                    categoryKey,
                    categoryName,
                    categoryWeightPercent,
                    categoryDisplayOrder,
                    questionText,
                    ResolveQuestionDisplayOrder(item.QuestionKey, item.QaReviewQuestionScoreId)));
            }
        }

        return result;
    }

    private static Dictionary<string, IReadOnlyList<AgentDashboardInlineComment>> ParseInlineComments(string? inlineCommentsJson)
    {
        if (string.IsNullOrWhiteSpace(inlineCommentsJson) || string.Equals(inlineCommentsJson.Trim(), "{}", StringComparison.Ordinal))
        {
            return new Dictionary<string, IReadOnlyList<AgentDashboardInlineComment>>(StringComparer.Ordinal);
        }

        try
        {
            var commentMap = JsonSerializer.Deserialize<Dictionary<string, List<QaInlineCommentEntry>>>(inlineCommentsJson, JsonOptions);
            if (commentMap is null || commentMap.Count == 0)
            {
                return new Dictionary<string, IReadOnlyList<AgentDashboardInlineComment>>(StringComparer.Ordinal);
            }

            return commentMap
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Key))
                .ToDictionary(
                    pair => pair.Key,
                    pair => (IReadOnlyList<AgentDashboardInlineComment>)(pair.Value ?? [])
                        .Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.Comment))
                        .Select(entry => new AgentDashboardInlineComment(
                            string.IsNullOrWhiteSpace(entry!.By) ? "QA Reviewer" : entry.By.Trim(),
                            (entry.On ?? string.Empty).Trim(),
                            (entry.Comment ?? string.Empty).Trim(),
                            (entry.Images ?? [])
                                .Where(image => !string.IsNullOrWhiteSpace(image))
                                .Select(image => image.Trim())
                                .ToArray()))
                        .ToList(),
                    StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, IReadOnlyList<AgentDashboardInlineComment>>(StringComparer.Ordinal);
        }
    }

    private static string ResolveFallbackQuestionText(string? questionKey)
    {
        var normalizedKey = questionKey?.Trim() ?? string.Empty;
        // Remove category prefix if present (e.g., "c1_accuracy_q1" -> "accuracy_q1")
        if (normalizedKey.Length > 2 && normalizedKey[0] == 'c' && char.IsDigit(normalizedKey[1]) && normalizedKey[2] == '_')
        {
            normalizedKey = normalizedKey.Substring(3);
        }

        return normalizedKey switch
        {
            "accuracy_q1" => "Did the agent provide correct policy or product details?",
            "accuracy_q2" => "Did the response avoid factual errors or contradictions?",
            "accuracy_q3" => "Were the next steps accurate and actionable?",
            "tone_q1" => "Did the agent acknowledge the customer concern with empathy?",
            "tone_q2" => "Was the tone respectful and professional throughout?",
            "tone_q3" => "Did the language stay clear, calm, and customer-friendly?",
            "resolution_q1" => "Was the core issue fully resolved?",
            "resolution_q2" => "Did the agent provide a complete and practical solution?",
            "resolution_q3" => "Did the agent set clear follow-up expectations when needed?",
            _ => string.IsNullOrWhiteSpace(questionKey) ? "Question" : questionKey.Trim()
        };
    }

    private static string ResolveCategoryTitle(string? categoryNameSnapshot, string? questionKey)
    {
        if (!string.IsNullOrWhiteSpace(categoryNameSnapshot))
        {
            return categoryNameSnapshot.Trim();
        }

        var normalizedQuestionKey = questionKey?.Trim() ?? string.Empty;
        // Remove category prefix if present (e.g., "c1_accuracy_q1" -> "accuracy_q1")
        if (normalizedQuestionKey.Length > 2 && normalizedQuestionKey[0] == 'c' && char.IsDigit(normalizedQuestionKey[1]) && normalizedQuestionKey[2] == '_')
        {
            normalizedQuestionKey = normalizedQuestionKey.Substring(3);
        }

        if (normalizedQuestionKey.StartsWith("accuracy_", StringComparison.OrdinalIgnoreCase))
        {
            return "Accuracy";
        }

        if (normalizedQuestionKey.StartsWith("tone_", StringComparison.OrdinalIgnoreCase))
        {
            return "Empathy";
        }

        if (normalizedQuestionKey.StartsWith("resolution_", StringComparison.OrdinalIgnoreCase))
        {
            return "Resolution";
        }

        return "Detailed Scoring";
    }

    private static double ResolveCategoryWeightPercent(string? categoryNameSnapshot, string? questionKey)
    {
        return ResolveCategoryTitle(categoryNameSnapshot, questionKey) switch
        {
            "Accuracy" => 35d,
            "Empathy" => 35d,
            "Resolution" => 30d,
            _ => 0d
        };
    }

    private static int ResolveCategoryDisplayOrder(string? categoryNameSnapshot, string? questionKey)
    {
        return ResolveCategoryTitle(categoryNameSnapshot, questionKey) switch
        {
            "Accuracy" => 1,
            "Empathy" => 2,
            "Resolution" => 3,
            _ => 99
        };
    }

    private static int ResolveQuestionDisplayOrder(string? questionKey, int fallbackId)
    {
        var knownOrderIndex = Array.IndexOf(QuestionScoreOrder, questionKey ?? string.Empty);
        return knownOrderIndex >= 0 ? knownOrderIndex + 1 : fallbackId;
    }

    private static string BuildCategoryKey(string? categoryTitle)
    {
        if (string.IsNullOrWhiteSpace(categoryTitle))
        {
            return "detailed-scoring";
        }

        var chars = categoryTitle
            .Trim()
            .ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray();
        var compacted = new string(chars);

        while (compacted.Contains("--", StringComparison.Ordinal))
        {
            compacted = compacted.Replace("--", "-", StringComparison.Ordinal);
        }

        return compacted.Trim('-');
    }

    private static string NormalizeCategoryName(string? categoryTitle)
    {
        var normalized = categoryTitle?.Trim().ToLowerInvariant() ?? string.Empty;
        return normalized switch
        {
            "empathy" => "tone",
            _ => normalized
        };
    }

    private static bool IsSystemQueueMessage(string? messageText)
    {
        if (string.IsNullOrWhiteSpace(messageText))
        {
            return false;
        }

        return string.Equals(messageText, QueueWelcomeMessage, StringComparison.Ordinal)
            || string.Equals(messageText, WaitingReplyMessage, StringComparison.Ordinal)
            || messageText.StartsWith("⚠ Final reminder:", StringComparison.Ordinal)
            || messageText.StartsWith("⏱ Conversation ended automatically", StringComparison.Ordinal);
    }

    private sealed record AgentDashboardTicketSeed(
        int SupportFaqId,
        string AgentName,
        string CustomerName,
        string ConcernSourceLabel,
        string ReviewerName,
        DateTime RatedAtUtc,
        DateTime ResolvedAtUtc,
        double AccuracyPoints,
        double TonePoints,
        double ResolutionPoints,
        double OverallPercent,
        string CategorySummaryLabel,
        int HandlingSeconds,
        DateTime? StartTimeUtc,
        DateTime? EndTimeUtc);

    private sealed record AgentResolvedTicketSeed(
        int SupportFaqId,
        string UserType,
        DateTime ResolvedAtUtc);

    private sealed record MonthlyAcwSummary(
        int AverageSeconds,
        DateTime LastUpdatedUtc);

    private sealed record ScoreBreakdown(
        double AccuracyPoints,
        double TonePoints,
        double ResolutionPoints)
    {
        public static readonly ScoreBreakdown Empty = new(0d, 0d, 0d);
    }

    private sealed record AgentNameSeed(
        int UserId,
        string? AgentName,
        string? AgentStatus);
}

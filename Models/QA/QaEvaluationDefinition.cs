namespace NextHorizon.Models.QA;

public sealed class QaEvaluationCategory
{
    public int QaEvaluationCategoryId { get; set; }

    public int QaEvaluationTemplateId { get; set; }

    public string Name { get; set; } = string.Empty;

    public decimal WeightPercent { get; set; }

    public int DisplayOrder { get; set; }
}

public sealed class QaEvaluationQuestion
{
    public int QaEvaluationQuestionId { get; set; }

    public int QaEvaluationCategoryId { get; set; }

    public string QuestionKey { get; set; } = string.Empty;

    public string Prompt { get; set; } = string.Empty;

    public int DisplayOrder { get; set; }
}

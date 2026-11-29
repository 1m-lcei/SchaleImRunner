namespace SchaleImRunner.Inference;

/// <summary>No completed placement agrees with the public observations.</summary>
public sealed class InconsistentPublicStateException()
    : InvalidOperationException("Public state has no consistent completed placement.");

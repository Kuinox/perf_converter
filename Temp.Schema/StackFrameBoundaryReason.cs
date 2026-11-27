namespace Temp.Schema;

public enum StackFrameBoundaryReason : byte
{
    Call = 0,
    TraceResume = 1,
    Return = 2,
    TraceEnd = 3,
    AuxLoss = 4,
    EndOfInput = 5,

    /// <summary>
    /// The frame never returned on its own: a return from one of its callers was seen first
    /// (tail jump, longjmp, exception unwinding, or a call that was really a jump). It ends at that return.
    /// </summary>
    Unwound = 6
}

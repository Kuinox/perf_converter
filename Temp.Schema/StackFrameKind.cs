namespace Temp.Schema;

public enum StackFrameKind : byte
{
    User = 0,
    Kernel = 1,

    /// <summary>
    /// Synthetic frame: the user-space trace stopped asynchronously (interrupt, fault) and resumed at the same place;
    /// the kernel was not traced, so its code is unknown. Child of the interrupted frame.
    /// </summary>
    Interrupt = 2
}

using iCourse.Models;

namespace iCourse.Messages
{
    record SetBatchFinishedMessage(BatchInfo BatchInfo, IReadOnlyList<BatchInfo>? Batches = null, bool Automatic = false);
}

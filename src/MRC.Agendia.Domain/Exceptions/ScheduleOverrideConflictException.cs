namespace MRC.Agendia.Domain.Exceptions
{
    /// <summary>
    /// Another schedule override already exists for that business and date. Maps to HTTP 400.
    ///
    /// <para>The message lives here rather than at each throw site because it is raised from two
    /// places that must be indistinguishable from outside: the application pre-check, and the
    /// unique-index violation the pre-check can lose a race to (#344).</para>
    /// </summary>
    public class ScheduleOverrideConflictException : DomainException
    {
        public override string Code => "SCHEDULE_OVERRIDE_CONFLICT";

        public ScheduleOverrideConflictException()
            : base("A schedule override already exists for that date in this business.")
        {
        }
    }
}

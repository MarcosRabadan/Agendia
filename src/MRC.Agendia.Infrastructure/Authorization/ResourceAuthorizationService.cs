using Microsoft.EntityFrameworkCore;
using MRC.Agendia.Application.Authorization;
using MRC.Agendia.Domain.Constants;
using MRC.Agendia.Domain.Entities;
using MRC.Agendia.Domain.Exceptions;

namespace MRC.Agendia.Infrastructure.Authorization
{
    /// <summary>
    /// Implementation of the resource-based authorization rules. Throws
    /// UnauthorizedAccessException when the user cannot operate on the
    /// requested resource.
    /// </summary>
    public class ResourceAuthorizationService : IResourceAuthorizationService
    {
        private readonly AgendiaDbContext _context;
        private readonly ICurrentUserContext _currentUser;
        private readonly ICurrentBusinessScope _businessScope;

        public ResourceAuthorizationService(AgendiaDbContext context,
                                            ICurrentUserContext currentUser,
                                            ICurrentBusinessScope businessScope)
        {
            _context = context;
            _currentUser = currentUser;
            _businessScope = businessScope;
        }

        private string RequireUserId()
        {
            if (!_currentUser.IsAuthenticated || string.IsNullOrEmpty(_currentUser.UserId))
                throw new UnauthorizedAccessException("User not authenticated.");
            return _currentUser.UserId!;
        }

        // ---------- BUSINESS ----------

        /// <inheritdoc />
        public async Task EnsureCanManageBusinessAsync(Guid businessId, CancellationToken cancellationToken = default)
        {
            await EnsureBusinessExistsAsync(businessId, cancellationToken);

            if (_currentUser.IsInRole(Roles.Admin)) return;
            var userId = RequireUserId();

            var isOwner = await _context.Businesses
                .AsNoTracking()
                .AnyAsync(b => b.Id == businessId && b.OwnerUserId == userId, cancellationToken);

            if (!isOwner)
                throw new UnauthorizedAccessException("You do not have permission to manage this business.");
        }

        /// <inheritdoc />
        public async Task EnsureCanManageBusinessResourcesAsync(Guid businessId, CancellationToken cancellationToken = default)
        {
            await EnsureBusinessExistsAsync(businessId, cancellationToken);
            await EnsureCallerIsStaffOfBusinessAsync(businessId, cancellationToken);
        }

        /// <summary>The permission half alone, for a business already known to exist.</summary>
        /// <remarks>
        /// Split out from <see cref="EnsureCanManageBusinessResourcesAsync"/> so that
        /// <see cref="EnsureCanManageAppointmentSeriesAsync"/> can ask for the permission without
        /// the existence check (#365). Everything that reaches THIS method directly has resolved
        /// the business id from a row that exists, so re-checking buys nothing and costs a
        /// decision that was already made elsewhere.
        /// </remarks>
        private async Task EnsureCallerIsStaffOfBusinessAsync(Guid businessId, CancellationToken cancellationToken)
        {
            if (_currentUser.IsInRole(Roles.Admin)) return;
            var userId = RequireUserId();

            // Business owner?
            var isOwner = await _context.Businesses
                .AsNoTracking()
                .AnyAsync(b => b.Id == businessId && b.OwnerUserId == userId, cancellationToken);
            if (isOwner) return;

            // Business employee?
            var isEmployee = await _context.Employees
                .AsNoTracking()
                .AnyAsync(e => e.BusinessId == businessId && e.UserId == userId && e.IsActive, cancellationToken);
            if (isEmployee) return;

            throw new UnauthorizedAccessException("You do not have permission to manage this business's resources.");
        }

        /// <summary>The business being operated on has to exist and be alive (#346).</summary>
        /// <remarks>
        /// The handlers that call <see cref="EnsureCanManageBusinessResourcesAsync"/> take the
        /// business id straight from the request, and nothing downstream questioned it: an Admin
        /// - which is also what the M2M provisioning token carries - returned before any query at
        /// all, so a stale id travelled to the INSERT and came back as an untranslated
        /// foreign-key violation, a 500 where the input deserved a 404. A SOFT-DELETED business
        /// was worse: the row is still there, so the foreign key held and no error was raised
        /// anywhere - the schedule simply ended up hanging off a business the API no longer
        /// serves. The owner branch would have caught that one on its own, but the employee
        /// branch never joins Businesses, so the staff of a business that was taken down went
        /// through too.
        ///
        /// <para>Appointments are the deliberate exception, and the reason
        /// <see cref="EnsureCallerIsStaffOfBusinessAsync"/> exists: a booking outlives its
        /// soft-deleted parents by decision (#292/#332), so <c>EnsureCanManageAppointmentAsync</c>
        /// never consults the business at all. Applying the check to SERIES made the two disagree
        /// - the classes of a business that had been taken down could be cancelled one at a time
        /// but not as a weekly series, which answered 404 (#365). Service, template and override
        /// DO pay for the check: no equivalent decision was ever made for them, and a
        /// soft-deleted business already answers 404 on its own endpoints
        /// (<c>Availability_DeNegocioBorrado_Devuelve404</c>).</para>
        ///
        /// <para>The same hole sat in <see cref="EnsureCanManageBusinessAsync"/>, the sibling that
        /// guards the business itself. <c>PUT /api/Business</c> was saved downstream by
        /// <c>BusinessService.UpdateAsync</c>, but <c>PUT .../cancellation-policy</c> was not: a
        /// stale id produced the very same 500, and on a soft-deleted business the tiers were
        /// written silently - and SURVIVED the restore, so a reopened academy came back governed
        /// by a policy written while it was down (#365).</para>
        ///
        /// <para>The query drops the global filters and re-states soft delete by hand, the #292
        /// pattern, because the business scope is part of those filters: with them on, another
        /// tenant's business would not "exist" for an Owner and their 403 would silently become a
        /// 404. Existence first, ownership second - so a business that exists and is not yours
        /// stays a 403, which is what <c>ScheduleCrossTenantTests</c> pins down. Note it checks
        /// <c>IsDeleted</c> and NOT <c>IsActive</c> on purpose: a paused business must still be
        /// configurable so it can be reopened.</para>
        /// </remarks>
        private async Task EnsureBusinessExistsAsync(Guid businessId, CancellationToken cancellationToken)
        {
            var exists = await _context.Businesses
                .AsNoTracking()
                .IgnoreQueryFilters()
                .AnyAsync(b => b.Id == businessId && !b.IsDeleted, cancellationToken);

            if (!exists)
                throw new BusinessNotFoundException(businessId);
        }

        // ---------- EMPLOYEE ----------

        /// <inheritdoc />
        public async Task EnsureCanViewEmployeeAsync(Guid employeeId, CancellationToken cancellationToken = default)
        {
            if (_currentUser.IsInRole(Roles.Admin)) return;
            var userId = RequireUserId();

            var employee = await _context.Employees
                .AsNoTracking()
                .Where(e => e.Id == employeeId)
                .Select(e => new { e.UserId, e.BusinessId })
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new EmployeeNotFoundException(employeeId);

            // The employee themselves
            if (employee.UserId == userId) return;

            // Owner of the employee's business
            var isOwner = await _context.Businesses
                .AsNoTracking()
                .AnyAsync(b => b.Id == employee.BusinessId && b.OwnerUserId == userId, cancellationToken);
            if (isOwner) return;

            throw new UnauthorizedAccessException("You do not have permission to view this employee.");
        }

        /// <inheritdoc />
        public async Task EnsureCanUpdateEmployeeAsync(Guid employeeId, CancellationToken cancellationToken = default)
        {
            // Same rules as view: admin, owner, or the employee themselves
            await EnsureCanViewEmployeeAsync(employeeId, cancellationToken);
        }

        /// <inheritdoc />
        public async Task EnsureCanDeleteEmployeeAsync(Guid employeeId, CancellationToken cancellationToken = default)
        {
            if (_currentUser.IsInRole(Roles.Admin)) return;
            var userId = RequireUserId();

            var businessId = await _context.Employees
                .AsNoTracking()
                .Where(e => e.Id == employeeId)
                .Select(e => (Guid?)e.BusinessId)
                .FirstOrDefaultAsync(cancellationToken);

            if (businessId is null)
                throw new EmployeeNotFoundException(employeeId);

            var isOwner = await _context.Businesses
                .AsNoTracking()
                .AnyAsync(b => b.Id == businessId.Value && b.OwnerUserId == userId, cancellationToken);

            if (!isOwner)
                throw new UnauthorizedAccessException("Only the business owner (or an admin) can delete employees.");
        }

        // ---------- APPOINTMENT ----------

        /// <summary>Appointments as resource authorization must see them.</summary>
        /// <remarks>
        /// Both appointment checks reach the owning business through the required
        /// <c>Appointment -> Employee -> Business</c> navigations, and both parents carry a
        /// soft-delete query filter. EF applies that filter to the INNER JOIN, which DROPS the
        /// appointment as soon as a participant is soft-deleted: the client of a live future
        /// booking was getting a 404 for their own appointment because the employee had left
        /// the business, and so was the owner (#292). An appointment keeps its history, so the
        /// filters come off here - and the two conditions that DO apply are re-stated, because
        /// <c>IgnoreQueryFilters</c> is all-or-nothing in EF 9:
        /// <list type="bullet">
        /// <item>the appointment itself must not be soft-deleted (a deleted one stays a 404);</item>
        /// <item>the caller's business scope still applies, so another tenant's appointment
        /// stays invisible as a 404 instead of becoming a 403 that would confirm it exists
        /// (the R7 convention).</item>
        /// </list>
        /// </remarks>
        private IQueryable<Appointment> AppointmentsForAuthorization()
            => _context.Appointments
                .AsNoTracking()
                .IgnoreQueryFilters()
                .Where(a => !a.IsDeleted
                    && (!_businessScope.IsRestricted
                        || _businessScope.BusinessIds.Contains(a.Employee.BusinessId)));

        /// <summary>Employees as resource authorization must see them.</summary>
        /// <remarks>
        /// Same reasoning as <see cref="AppointmentsForAuthorization"/> (#292), applied to the
        /// employee lookup that #292 did not reach: an appointment keeps its history when a
        /// participant is soft-deleted, so acting on one whose employee has left the business
        /// must stay possible. With the filters on, a soft-deleted employee - or a live one whose
        /// BUSINESS is soft-deleted, since the required Employee -&gt; Business navigation turns
        /// the projection into an INNER JOIN - produced a 404 that contradicted the appointment
        /// service, which explicitly supports a status/notes change with a soft-deleted
        /// participant.
        ///
        /// The business scope is re-stated by hand because <c>IgnoreQueryFilters</c> is
        /// all-or-nothing in EF 9: another tenant's employee must stay invisible as a 404, not
        /// become a 403 that would confirm it exists (the R7 convention).
        ///
        /// This does NOT weaken booking: the scheduling validator reads the employee through the
        /// filtered repository, so creating on a soft-deleted employee still fails with the very
        /// same EmployeeNotFoundException. Only the layer that raises it changes.
        /// </remarks>
        private IQueryable<Employee> EmployeesForAuthorization()
            => _context.Employees
                .AsNoTracking()
                .IgnoreQueryFilters()
                .Where(e => !_businessScope.IsRestricted
                    || _businessScope.BusinessIds.Contains(e.BusinessId));

        /// <inheritdoc />
        public async Task EnsureCanManageAppointmentAsync(Guid appointmentId, CancellationToken cancellationToken = default)
        {
            if (_currentUser.IsInRole(Roles.Admin)) return;
            var userId = RequireUserId();

            var appointment = await AppointmentsForAuthorization()
                .Where(a => a.Id == appointmentId)
                .Select(a => new
                {
                    a.ClientUserId,
                    a.EmployeeId,
                    BusinessId = a.Employee.BusinessId,
                    OwnerUserId = a.Employee.Business.OwnerUserId,
                    EmployeeUserId = a.Employee.UserId
                })
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new AppointmentNotFoundException(appointmentId);

            // Business owner
            if (appointment.OwnerUserId == userId) return;

            // Employee of the business (any, not only the appointment's)
            var isEmployeeOfBusiness = await _context.Employees
                .AsNoTracking()
                .AnyAsync(e => e.BusinessId == appointment.BusinessId && e.UserId == userId && e.IsActive, cancellationToken);
            if (isEmployeeOfBusiness) return;

            // The appointment's client
            if (appointment.ClientUserId == userId) return;

            throw new UnauthorizedAccessException("You do not have permission to manage this appointment.");
        }

        /// <inheritdoc />
        public async Task EnsureCanCreateAppointmentAsync(string clientUserId, Guid employeeId, CancellationToken cancellationToken = default)
        {
            if (_currentUser.IsInRole(Roles.Admin)) return;
            var userId = RequireUserId();

            // NOTE (R7): for an Owner/Employee caller the business scope restricts this to their
            // own business(es), so targeting an employee of ANOTHER business surfaces
            // EmployeeNotFoundException (404) here rather than 403. It still denies correctly -
            // only the status code differs. (Admin is unscoped and returned above; a Client is
            // handled explicitly at the end.)
            // Target employee and their business
            var employee = await EmployeesForAuthorization()
                .Where(e => e.Id == employeeId)
                .Select(e => new { e.BusinessId, BusinessOwnerUserId = e.Business.OwnerUserId })
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new EmployeeNotFoundException(employeeId);

            // Owner of the employee's business
            if (employee.BusinessOwnerUserId == userId) return;

            // Employee of the same business
            var isEmployeeOfBusiness = await _context.Employees
                .AsNoTracking()
                .AnyAsync(e => e.BusinessId == employee.BusinessId && e.UserId == userId && e.IsActive, cancellationToken);
            if (isEmployeeOfBusiness) return;

            // A Client can only create an appointment for their own user id.
            if (_currentUser.IsInRole(Roles.Client))
            {
                if (clientUserId == userId) return;

                throw new UnauthorizedAccessException("You can only create appointments for your own client account.");
            }

            throw new UnauthorizedAccessException("You do not have permission to create this appointment.");
        }

        /// <inheritdoc />
        public async Task EnsureCanManageAppointmentSeriesAsync(Guid seriesId, CancellationToken cancellationToken = default)
        {
            // Resolve the owning business from any (live) appointment of the series.
            // Doubles as an existence check: an empty series is a 404. The query deliberately
            // drops the filters (#292), so the series stays reachable when its parents are
            // soft-deleted - which is why the staff-only check follows: running the #346
            // existence check here would undo that on the very next line, and the business id
            // came from a real row anyway, so there is nothing stale to catch (#365).
            //
            // This unblocks CANCEL and DELETE, not MOVE: MoveSeriesAsync re-validates every
            // occurrence through IAppointmentSchedulingValidator, which resolves the business
            // through the FILTERED repository and raises BusinessNotFoundException itself, so
            // moving a series of a soft-deleted business still answers 404. That is the shape we
            // want - winding an academy down means closing what is booked, not booking it into
            // new dates - and MoverSerieDeNegocioBorrado_Sigue404_PeroPorElValidador pins it.
            var businessId = await AppointmentsForAuthorization()
                .Where(a => a.SeriesId == seriesId)
                .Select(a => (Guid?)a.Employee.BusinessId)
                .FirstOrDefaultAsync(cancellationToken);

            if (businessId is null)
                throw new AppointmentSeriesNotFoundException(seriesId);

            await EnsureCallerIsStaffOfBusinessAsync(businessId.Value, cancellationToken);
        }

        // ---------- BUSINESS-SCOPED RESOURCES (with id lookup) ----------

        /// <inheritdoc />
        public async Task EnsureCanManageServiceAsync(Guid serviceId, CancellationToken cancellationToken = default)
        {
            var businessId = await _context.Services
                .AsNoTracking()
                .Where(s => s.Id == serviceId)
                .Select(s => (Guid?)s.BusinessId)
                .FirstOrDefaultAsync(cancellationToken);

            if (businessId is null)
                throw new ServiceNotFoundException(serviceId);

            await EnsureCanManageBusinessResourcesAsync(businessId.Value, cancellationToken);
        }

        /// <inheritdoc />
        public async Task EnsureCanManageScheduleTemplateAsync(Guid templateId, CancellationToken cancellationToken = default)
        {
            var businessId = await _context.ScheduleTemplates
                .AsNoTracking()
                .Where(t => t.Id == templateId)
                .Select(t => (Guid?)t.BusinessId)
                .FirstOrDefaultAsync(cancellationToken);

            if (businessId is null)
                throw new ScheduleTemplateNotFoundException(templateId);

            await EnsureCanManageBusinessResourcesAsync(businessId.Value, cancellationToken);
        }

        /// <inheritdoc />
        public async Task EnsureCanManageScheduleOverrideAsync(Guid overrideId, CancellationToken cancellationToken = default)
        {
            var businessId = await _context.ScheduleOverrides
                .AsNoTracking()
                .Where(o => o.Id == overrideId)
                .Select(o => (Guid?)o.BusinessId)
                .FirstOrDefaultAsync(cancellationToken);

            if (businessId is null)
                throw new ScheduleOverrideNotFoundException(overrideId);

            await EnsureCanManageBusinessResourcesAsync(businessId.Value, cancellationToken);
        }
    }
}

using System;
using CrmEarlyBound;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Plugins.Common;

namespace Plugins
{
    public sealed class RecordGuard : PluginBase
    {
        private const int MaxBookingDays = 30;

        public RecordGuard() : base(typeof(RecordGuard)) { }

        protected override void ExecuteCdsPlugin(ILocalPluginContext localContext)
        {
            var context = localContext.PluginExecutionContext;
            var service = localContext.CurrentUserService;

            if (context.MessageName != "Create" && context.MessageName != "Update")
                return;

            if (!context.InputParameters.Contains("Target") || !(context.InputParameters["Target"] is Entity target))
                return;

            bool isCreate = context.MessageName == "Create";
            Entity preImage = !isCreate && context.PreEntityImages.Contains("PreImage")
                ? context.PreEntityImages["PreImage"]
                : null;

            if (!isCreate && preImage == null)
                Helper.Fail("RecordGuard PreImage is missing.");

            switch (context.PrimaryEntityName)
            {
                case pc_Tenancy.EntityLogicalName:
                    HandleTenancy(service, target, preImage, isCreate);
                    break;

                case pc_Visit.EntityLogicalName:
                    HandleVisit(service, target, preImage, isCreate);
                    break;
            }
        }

        #region Tenancy Rules

        private static void HandleTenancy(
            IOrganizationService service,
            Entity target,
            Entity preImage,
            bool isCreate)
        {
            if (!isCreate &&
                !target.Contains("pc_unit") &&
                !target.Contains("pc_startdate") &&
                !target.Contains("pc_enddate"))
            {
                return;
            }

            var tenancy = Helper.Merge<pc_Tenancy>(target, preImage);
            var previous = preImage?.ToEntity<pc_Tenancy>();

            if (tenancy.pc_Unit == null || !tenancy.pc_StartDate.HasValue)
                Helper.Fail("Tenancy Unit and Start Date are required.");

            if (tenancy.pc_EndDate.HasValue && tenancy.pc_EndDate.Value.Date < tenancy.pc_StartDate.Value.Date)
                Helper.Fail("Tenancy End Date cannot be before Start Date.");

            PreventOverlappingTenancies(service, tenancy);

            if (!isCreate && !Helper.Same(previous.pc_Unit, tenancy.pc_Unit))
                PreventUnitChangeIfCasesExist(service, tenancy.Id);

            if (!isCreate && (target.Contains("pc_startdate") || target.Contains("pc_enddate")))
                ProtectExistingVisits(service, tenancy);
        }

        private static void PreventOverlappingTenancies(IOrganizationService service, pc_Tenancy tenancy)
        {
            var query = new QueryExpression(pc_Tenancy.EntityLogicalName)
            {
                ColumnSet = new ColumnSet(false),
                TopCount = 1
            };

            query.Criteria.AddCondition("pc_unit", ConditionOperator.Equal, tenancy.pc_Unit.Id);

            if (tenancy.Id != Guid.Empty)
                query.Criteria.AddCondition("pc_tenancyid", ConditionOperator.NotEqual, tenancy.Id);

            var endFilter = new FilterExpression(LogicalOperator.Or);
            endFilter.AddCondition("pc_enddate", ConditionOperator.Null);
            endFilter.AddCondition("pc_enddate", ConditionOperator.GreaterEqual, tenancy.pc_StartDate.Value.Date);
            query.Criteria.AddFilter(endFilter);

            if (tenancy.pc_EndDate.HasValue)
                query.Criteria.AddCondition("pc_startdate", ConditionOperator.LessEqual, tenancy.pc_EndDate.Value.Date);

            if (service.RetrieveMultiple(query).Entities.Count > 0)
                Helper.Fail("Another Tenancy already overlaps this Unit's dates.");
        }

        private static void PreventUnitChangeIfCasesExist(IOrganizationService service, Guid tenancyId)
        {
            var query = new QueryExpression(Incident.EntityLogicalName)
            {
                ColumnSet = new ColumnSet(false),
                TopCount = 1
            };
            query.Criteria.AddCondition("pc_tenancy", ConditionOperator.Equal, tenancyId);

            if (service.RetrieveMultiple(query).Entities.Count > 0)
                Helper.Fail("Cannot change Unit because this Tenancy already has Cases.");
        }

        private static void ProtectExistingVisits(IOrganizationService service, pc_Tenancy tenancy)
        {
            var query = new QueryExpression(pc_Visit.EntityLogicalName)
            {
                ColumnSet = new ColumnSet("pc_scheduledstart", "pc_scheduledend")
            };

            var caseLink = query.AddLink(Incident.EntityLogicalName, "pc_case", "incidentid", JoinOperator.Inner);
            caseLink.LinkCriteria.AddCondition("pc_tenancy", ConditionOperator.Equal, tenancy.Id);

            DateTime tenancyStart = tenancy.pc_StartDate.Value.Date;
            DateTime? tenancyEnd = tenancy.pc_EndDate?.Date;

            foreach (var record in service.RetrieveMultiple(query).Entities)
            {
                var visit = record.ToEntity<pc_Visit>();
                if (!visit.pc_ScheduledStart.HasValue || !visit.pc_ScheduledEnd.HasValue)
                    continue;

                if (Helper.EgyptDate(visit.pc_ScheduledStart.Value) < tenancyStart ||
                    (tenancyEnd.HasValue && Helper.EgyptDate(visit.pc_ScheduledEnd.Value) > tenancyEnd.Value))
                {
                    Helper.Fail("Tenancy dates cannot exclude an existing scheduled Visit.");
                }
            }
        }

        #endregion

        #region Visit Rules

        private static void HandleVisit(
            IOrganizationService service,
            Entity target,
            Entity preImage,
            bool isCreate)
        {
            bool scheduleChanged =
                isCreate ||
                target.Contains("pc_scheduledstart") ||
                target.Contains("pc_scheduledend");

            bool caseChanged = target.Contains("pc_case");
            bool statusChanged = target.Contains("pc_visitstatus");

            if (!scheduleChanged && !caseChanged && !statusChanged)
                return;

            var visit = Helper.Merge<pc_Visit>(target, preImage);

            if (visit.pc_Case == null || !visit.pc_ScheduledStart.HasValue || !visit.pc_ScheduledEnd.HasValue)
                Helper.Fail("Visit Case, Scheduled Start, and Scheduled End are required.");

            DateTime startUtc = Helper.AsUtc(visit.pc_ScheduledStart.Value);
            DateTime endUtc = Helper.AsUtc(visit.pc_ScheduledEnd.Value);

            if (endUtc <= startUtc)
                Helper.Fail("Visit End time must be after Start time.");

            if (isCreate || target.Contains("pc_scheduledstart"))
            {
                DateTime now = DateTime.UtcNow;
                if (startUtc < now)
                    Helper.Fail("Visit cannot be scheduled in the past.");
                if (startUtc > now.AddDays(MaxBookingDays))
                    Helper.Fail($"Visit cannot be scheduled more than {MaxBookingDays} days ahead.");
            }

            if (scheduleChanged || caseChanged)
            {
                ValidateVisitWithinTenancy(service, visit.pc_Case, startUtc, endUtc);
            }

            if (visit.pc_VisitStatus == pc_VisitStatus.Completed && !visit.pc_ActualMinutes.HasValue)
            {
                int minutes = (int)Math.Round((endUtc - startUtc).TotalMinutes);
                if (minutes > 0)
                    target["pc_actualminutes"] = minutes;
            }
        }

        private static void ValidateVisitWithinTenancy(
            IOrganizationService service,
            EntityReference caseRef,
            DateTime startUtc,
            DateTime endUtc)
        {
            var caseRecord = service.Retrieve(
                Incident.EntityLogicalName,
                caseRef.Id,
                new ColumnSet("pc_tenancy")).ToEntity<Incident>();

            if (caseRecord.pc_Tenancy == null)
                Helper.Fail("Visit's Case must be linked to a Tenancy.");

            var tenancy = service.Retrieve(
                pc_Tenancy.EntityLogicalName,
                caseRecord.pc_Tenancy.Id,
                new ColumnSet("pc_startdate", "pc_enddate")).ToEntity<pc_Tenancy>();

            if (!tenancy.pc_StartDate.HasValue)
                return;

            DateTime visitStart = Helper.EgyptDate(startUtc);
            DateTime visitEnd = Helper.EgyptDate(endUtc);
            DateTime tenancyStart = tenancy.pc_StartDate.Value.Date;
            DateTime? tenancyEnd = tenancy.pc_EndDate?.Date;

            if (visitStart < tenancyStart || (tenancyEnd.HasValue && visitEnd > tenancyEnd.Value))
                Helper.Fail("Visit schedule must fall within the Tenancy dates.");
        }

        #endregion
    }
}

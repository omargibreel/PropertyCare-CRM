using System;
using CrmEarlyBound;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Plugins.Common;

namespace Plugins
{
    public sealed class CaseGuard : PluginBase
    {
        public CaseGuard() : base(typeof(CaseGuard)) { }

        protected override void ExecuteCdsPlugin(ILocalPluginContext localContext)
        {
            var context = localContext.PluginExecutionContext;
            var service = localContext.CurrentUserService;

            if (context.MessageName != "Create" && context.MessageName != "Update")
                return;

            if (context.PrimaryEntityName != Incident.EntityLogicalName)
                return;

            if (!context.InputParameters.Contains("Target") || !(context.InputParameters["Target"] is Entity target))
                return;

            bool isCreate = context.MessageName == "Create";
            Entity preImage = !isCreate && context.PreEntityImages.Contains("PreImage")
                ? context.PreEntityImages["PreImage"]
                : null;

            if (!isCreate && preImage == null)
                Helper.Fail("Case PreImage is missing.");

            var current = Helper.Merge<Incident>(target, preImage);

            if (current.pc_IsPropertyCare != true)
                return;

            if (string.IsNullOrWhiteSpace(current.Title) ||
                current.CustomerId == null ||
                current.pc_Property == null ||
                current.pc_Unit == null ||
                current.pc_Tenancy == null)
            {
                Helper.Fail("Title, Customer, Property, Unit, and Tenancy are required.");
            }

            if (isCreate ||
                target.Contains("customerid") ||
                target.Contains("pc_property") ||
                target.Contains("pc_unit") ||
                target.Contains("pc_tenancy"))
            {
                ValidateRelationships(service, current, checkActiveDates: isCreate);
            }

            if (isCreate && !target.Contains("pc_responseby"))
            {
                SetResponseDeadline(target, current.PriorityCode);
            }
        }

        private static void ValidateRelationships(
            IOrganizationService service,
            Incident current,
            bool checkActiveDates)
        {
            var unit = service.Retrieve(
                pc_Unit.EntityLogicalName,
                current.pc_Unit.Id,
                new ColumnSet("pc_property")).ToEntity<pc_Unit>();

            if (!Helper.Same(unit.pc_Property, current.pc_Property))
                Helper.Fail("Selected Unit does not belong to the selected Property.");

            var tenancy = service.Retrieve(
                pc_Tenancy.EntityLogicalName,
                current.pc_Tenancy.Id,
                new ColumnSet("pc_unit", "pc_resident", "pc_startdate", "pc_enddate"))
                .ToEntity<pc_Tenancy>();

            if (!Helper.Same(tenancy.pc_Unit, current.pc_Unit) ||
                !Helper.Same(tenancy.pc_Resident, current.CustomerId))
            {
                Helper.Fail("Tenancy must match both the Unit and the Resident (Customer).");
            }

            if (checkActiveDates && tenancy.pc_StartDate.HasValue)
            {
                DateTime today = Helper.EgyptDate(DateTime.UtcNow);
                DateTime start = tenancy.pc_StartDate.Value.Date;
                DateTime? end = tenancy.pc_EndDate?.Date;

                if (today < start || (end.HasValue && today > end.Value))
                    Helper.Fail("Cannot open a Case for an inactive or expired Tenancy.");
            }
        }

        private static void SetResponseDeadline(Entity target, Incident_PriorityCode? priority)
        {
            int hours;
            switch (priority ?? Incident_PriorityCode.Normal)
            {
                case Incident_PriorityCode.High: hours = 4; break;
                case Incident_PriorityCode.Low:  hours = 72; break;
                default:                         hours = 24; break;
            }

            target["pc_responseby"] = DateTime.UtcNow.AddHours(hours);
        }
    }
}

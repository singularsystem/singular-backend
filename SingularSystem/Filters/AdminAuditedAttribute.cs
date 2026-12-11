using System;
using Microsoft.AspNetCore.Mvc;
using SingularSystem.Filters;

namespace SingularSystem.Filters
{
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    public sealed class AdminAuditedAttribute : TypeFilterAttribute
    {
        public AdminAuditedAttribute(string actionName)
            : base(typeof(AdminAuditActionFilter))
        {
            Arguments = new object[] { actionName };
        }
    }
}

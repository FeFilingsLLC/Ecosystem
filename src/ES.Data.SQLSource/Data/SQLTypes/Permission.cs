using Fe.Core.Interfaces;
using System;

namespace ES.Data.SQLSource.Data.SQLTypes
{
    public class Permission
    {
        #region Properties
        public string PermissionID { get; set; }
        public string Description { get; set; }
        #endregion

        #region Constructor
        public Permission(IPermission permission)
        {
            PermissionID = permission.PermissionID;
            Description = permission.Description;
        }

        public Permission()
        {
        }
        #endregion
    }
}

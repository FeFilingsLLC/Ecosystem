using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Proto.Routine;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;

namespace ES.Engine.CenterConsole.ViewModels.Routines
{
    public class TaskEditorViewModel : RoutineManagerAPIAccess
    {
        #region Members
        RoutineTaskViewModel _task;
        #endregion

        #region Properties

        #region Commands
        public ICommand SaveCommand => new Command(() => SaveChanges());
        public ICommand RevertCommand => new Command(() => UndoChanges());
        #endregion

        public RoutineTaskViewModel RoutineTask => _task;
        #endregion

        #region Constructor
        public TaskEditorViewModel(BaseViewModel parent) : base(parent)
        {
            if (parent is RoutineTaskViewModel taskVM)
                _task = taskVM;
            else
                throw new Exception("Tried to create task editor view model with incorrect parent of type: " + parent.GetType().FullName);
        }
        #endregion

        #region Methods
        public override bool SaveChanges()
        {
            return RoutineTask.SaveChanges();
        }

        public override bool UndoChanges()
        {
            return RoutineTask.UndoChanges();
        }
        #endregion
    }
}

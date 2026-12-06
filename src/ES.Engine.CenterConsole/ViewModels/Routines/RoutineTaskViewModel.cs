using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Engine.CenterConsole.Views;
using Fe.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;

namespace ES.Engine.CenterConsole.ViewModels.Routines
{
    public class RoutineTaskViewModel : RoutineManagerAPIAccess
    {
        #region Members
        private ES.Proto.Routine.RoutineTask _routineTask;

        string _taskId = string.Empty;
        string _command = string.Empty;
        #endregion

        #region Properties

        #region Commands
        public ICommand EditTaskCommand => new Command(() => EditTask());
        #endregion

        public ES.Proto.Routine.RoutineTask RoutineTask => _routineTask;

        public TaskParametersViewModel TaskParameters { get; private set; }

        public string TaskId
        {
            get => _taskId;
            set => SetProperty(ref _taskId, value);
        }

        public string Command
        {
            get => _command;
            set => SetProperty(ref _command, value);
        }
        #endregion

        #region Constructor
        public RoutineTaskViewModel(BaseViewModel parent, Proto.Routine.RoutineTask routineTask) : base(parent)
        {
            _routineTask = routineTask;
            _taskId = routineTask.Taskid;
            _command = routineTask.Command;

            TaskParameters = new TaskParametersViewModel(this);
        }
        #endregion

        #region Methods
        public async void EditTask()
        {
            // Open task editor window
            TaskEditorPage editor = new TaskEditorPage(this);

            await Shell.Current.Navigation.PushAsync(editor);
        }
        public override bool SaveChanges()
        {
            try
            {
                _routineTask.Taskid = TaskId;
                _routineTask.Command = Command;

                if (!TaskParameters.SaveChanges())
                {
                    Logging.Warn($"Failed to save changes to parameters for task {TaskId}");
                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to save changes to routine task {TaskId}: {exc}");

                return false;
            }

            return true;
        }

        public override bool UndoChanges()
        {
            try
            {

                TaskId = _routineTask.Taskid;
                Command = _routineTask.Command;

                if (!TaskParameters.UndoChanges())
                {
                    Logging.Warn($"Failed to revert changes to parameters for task {TaskId}");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to revert changes to routine task {TaskId}: {exc}");

                return false;
            }

            return true;
        }
        #endregion
    }
}

using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Engine.CenterConsole.Views;
using ES.Proto.Routine;
using Fe.Core;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;

namespace ES.Engine.CenterConsole.ViewModels.Routines
{
    public class RoutineViewModel : RoutineManagerAPIAccess
    {
        #region Members
        string _name = string.Empty;
        string _group = string.Empty;
        bool _enabled = false;
        RoutineTaskViewModel _selectedTask = null;
        ScheduleViewModel _scheduleVM = null;

        ES.Proto.Routine.Routine _routine;
        #endregion

        #region Properties

        #region Commands

        #endregion

        public ES.Proto.Routine.Routine Routine => _routine;

        public ObservableCollection<RoutineTaskViewModel> Tasks { get; set; } = new ObservableCollection<RoutineTaskViewModel>();
        public RoutineTaskViewModel SelectedTask
        {
            get => _selectedTask;
            set => SetProperty(ref _selectedTask, value);
        }

        public ScheduleViewModel Schedule
        {
            get => _scheduleVM;
            set => SetProperty(ref _scheduleVM, value);
        }

        public string Name
        {
            get => _name;
            set => SetProperty(ref _name, value);
            
        }

        public bool Enabled
        {
            get => _enabled;
            set => SetProperty(ref _enabled, value);
        }

        /// <summary>
        /// Which group this routine is filed under; empty means it is filed nowhere.
        ///
        /// ⚠️ SAVED BY THE ROUTINE ITSELF. This console's save sends the WHOLE routine back and the manager
        /// replaces the definition, so a view model that dropped the group would un-file the routine every
        /// time someone edited its name.
        /// </summary>
        public string Group
        {
            get => _group;
            set => SetProperty(ref _group, value);
        }

        /// <summary>
        /// Whether there is a group to show. ⚠️ NOT a bare binding on Group: an empty label in a row is a gap
        /// the eye reads as a field that failed to load.
        /// </summary>
        public bool HasGroup => !string.IsNullOrEmpty(Group);
        #endregion

        #region Constructor
        public RoutineViewModel(BaseViewModel parent, ES.Proto.Routine.Routine routine) : base(parent)
        {
            _routine = routine;

            _name = routine.Routinename;
            _enabled = routine.Enabled;
            _group = routine.Group ?? string.Empty;

            foreach (RoutineTask task in routine.Tasks)
                Tasks.Add(new RoutineTaskViewModel(this, task));

            Schedule = new ScheduleViewModel(this);
        }
        #endregion

        #region Methods
        public void AddTask()
        {
            RoutineTask newTask = new RoutineTask()
            {
                Taskid = Guid.NewGuid().ToString(),
                Parameters = new Fe.Proto.Config.Configuration()
            };

            _routine.Tasks.Add(newTask);

            Tasks.Add(new RoutineTaskViewModel(this, newTask));
        }

        public void RemoveSelectedTask()
        {
            if (SelectedTask == null)
                return;

            _routine.Tasks.Remove(SelectedTask.RoutineTask);

            Tasks.Remove(SelectedTask);
        }

        public override bool SaveChanges()
        {
            try
            {
                _routine.Routinename = Name;
                _routine.Enabled = Enabled;

                // ⚠️ Carried on the way back, or an edit here un-files a routine the owner filed elsewhere.
                _routine.Group = Group ?? string.Empty;

                foreach (var taskVM in Tasks)
                    if (!taskVM.SaveChanges())
                    {
                        Logging.Warn($"Failed to save changes to task {taskVM.TaskId} in routine {_routine.Routineid}");
                        return false;
                    }

                Schedule.SaveChanges();

                if (!RoutineManagerClient.UpdateRoutine(_routine))
                    Logging.Warn($"Failed to update routine {_routine.Routineid}");
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to save changes to routine {_routine.Routineid}: {exc}");

                return false;
            }

            return true;
        }
        public override bool UndoChanges()
        {
            try
            {
                Name = _routine.Routinename;
                Enabled = _routine.Enabled;
                Group = _routine.Group ?? string.Empty;

                foreach (var taskVM in Tasks)
                    if (!taskVM.UndoChanges())
                    {
                        Logging.Warn($"Failed to undo changes to task {taskVM.TaskId} in routine {_routine.Routineid}");

                        return false;
                    }

                if (!Schedule.UndoChanges())
                {
                    Logging.Warn($"Failed to undo changes to schedule in routine {_routine.Routineid}");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to undo changes to routine {_routine.Routineid}: {exc}");

                return false;
            }

            return true;
        }
        #endregion

    }
}

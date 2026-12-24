using ES.Engine.CenterConsole.ViewModels.Base;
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
    public class RoutineManagerViewModel : RoutineManagerAPIAccess
    {
        #region Members
        private RoutineViewModel _selectedRoutine;
        #endregion

        #region Properties

        #region Command
        public ICommand AddRoutineCommand => new Command(() => AddRoutine());
        public ICommand RemoveRoutineCommand => new Command(() => RemoveRoutine());
        public ICommand SaveRoutineCommand => new Command(() => SaveChanges());
        public ICommand UndoChangesCommand => new Command(() => UndoChanges());
        public ICommand AddTaskCommand => new Command(() => AddTask());
        public ICommand RemoveTaskCommand => new Command(() => RemoveTask());
        #endregion

        /// <summary>
        /// The routines, GROUPED: the ones filed under the same name together, and the ones filed nowhere
        /// last, so a long list is still a list someone can read.
        ///
        /// ⚠️ ORDERED ONCE HERE, FROM THE ROUTINE'S OWN `group` — never re-sorted by hand and never ordered
        /// differently per console. The group is the only thing that says two routines are related, so the
        /// order it implies has to come from the same field everywhere.
        /// </summary>
        public ObservableCollection<RoutineViewModel> Routines { get; set; } = new ObservableCollection<RoutineViewModel>();

        /// <summary>
        /// The group names the MANAGER knows, read once with the routine list. The page offers them beside
        /// the routine's own group field, so an owner filing a routine can pick a name the manager has rather
        /// than type a spelling that becomes a second group of the same name.
        ///
        /// ⚠️ ASKED FOR, NEVER KEPT HERE. The manager owns the names (RoutineGroups.cfg) and the web console
        /// asks it the same way; a console with its own list is the drift this design exists to avoid.
        ///
        /// ⚠️ THE FIRST ENTRY IS ALWAYS THE EMPTY ONE — "no group" — and it is not one of the manager's names.
        /// If the manager cannot answer, the list holds just that entry and the field below stays free text,
        /// which is how a routine is still filed into a group the manager has never seen.
        /// </summary>
        public ObservableCollection<string> Groups { get; set; } = new ObservableCollection<string>();

        public RoutineViewModel SelectedRoutine
        {
            get => _selectedRoutine;
            set => SetProperty(ref _selectedRoutine, value);
        }
        #endregion

        #region Constructor
        public RoutineManagerViewModel(BaseViewModel parent) : base(parent)
        {
            // Get all routines from the service and create view models for them
            if (!RoutineManagerClient.GetRoutineIds(out var routineIds))
            {
                Logging.Warn("Failed to get routine ids from service, unable to populate routine list");

                return;
            }

            foreach (var routineId in routineIds)
                if (RoutineManagerClient.GetRoutine(routineId, out var routine))
                    Routines.Add(new RoutineViewModel(this, routine));

            // ⚠️ THE EMPTY CHOICE FIRST, and it is the VERB "no group": an absent group means "keep what
            // the routine had" on every write path, so taking a routine out of its group has to be something
            // the owner can pick rather than something they can only fail to type.
            Groups.Add(string.Empty);

            // ⚠️ A manager that cannot answer is NOT fatal and is not retried: the routine list is the page
            // and the names are a hint beside it, so the free-text field below still takes any name.
            if (RoutineManagerClient.GetRoutineGroups(out var groupNames))
                foreach (var name in groupNames)
                    Groups.Add(name);

            Sort();
        }

        /// <summary>
        /// Filed-together first, the ones filed nowhere last, alphabetical within each. ⚠️ An empty group
        /// sorts to the END on purpose: "no group" is the absence of a decision, not a group called "".
        /// </summary>
        private void Sort()
        {
            var ordered = Routines
                .OrderBy(r => string.IsNullOrEmpty(r.Group) ? 1 : 0)
                .ThenBy(r => r.Group, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (int index = 0; index < ordered.Count; index++)
            {
                int current = Routines.IndexOf(ordered[index]);

                if (current != index)
                    Routines.Move(current, index);
            }
        }
        #endregion

        #region Methods
        private void AddTask()
        {
            if (SelectedRoutine == null)
                return;
            SelectedRoutine.AddTask();
        }

        private void RemoveTask()
        {
            if (SelectedRoutine == null)
                return;
            SelectedRoutine.RemoveSelectedTask();
        }

        private void AddRoutine()
        {
            ES.Proto.Routine.Routine routine = new ES.Proto.Routine.Routine()
            {
                Routinename = "New Routine",
                Routineid = Guid.NewGuid().ToString(),
                Enabled = false,
                Schedule = new ES.Proto.Routine.Schedule() { Cron = "* * * * *" }
            };

            if (RoutineManagerClient.AddRoutine(routine))
            {
                Routines.Add(new RoutineViewModel(this, routine));

                // Re-sorted rather than appended: a new routine that belongs to an existing group belongs
                // WITH it, and a list that only ever grows at the bottom stops being a grouping.
                Sort();
            }
        }

        private void RemoveRoutine()
        {
            if (SelectedRoutine == null)
                return;

            if (RoutineManagerClient.DeleteRoutine(SelectedRoutine.Routine.Routineid))
                Routines.Remove(SelectedRoutine);
        }

        public override bool SaveChanges()
        {
            if (SelectedRoutine == null)
                return false;

            return SelectedRoutine.SaveChanges();
        }

        public override bool UndoChanges()
        {
            if (SelectedRoutine == null)
                return false;

            return SelectedRoutine.UndoChanges();
        }
        #endregion
    }
}

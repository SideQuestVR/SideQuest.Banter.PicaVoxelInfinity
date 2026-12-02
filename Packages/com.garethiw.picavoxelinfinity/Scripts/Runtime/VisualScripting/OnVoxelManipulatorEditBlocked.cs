using Unity.VisualScripting;

namespace PicaVoxel.VisualScripting
{
    /// <summary>
    /// An edit was refused because the chunk hasn't got the edits saved for it: "Pending" while they load, "Failed" while
    /// the persister is still retrying. It fires on every refused edit, so a graph showing a message can keep it up for
    /// as long as it keeps coming.
    /// </summary>
    [UnitTitle("On Voxel Manipulator Edit Blocked")]
    [UnitShortTitle("On Voxel Manipulator Edit Blocked")]
    [UnitCategory("Events\\PicaVoxel")]
    public class OnVoxelManipulatorEditBlocked : EventUnit<string>
    {
        [DoNotSerialize]
        public ValueOutput state;

        protected override bool register => true;

        public override EventHook GetHook(GraphReference reference)
        {
            return new EventHook("OnVoxelManipulatorEditBlocked");
        }

        protected override void Definition()
        {
            base.Definition();

            state = ValueOutput<string>("State");
        }

        protected override bool ShouldTrigger(Flow flow, string data)
        {
            return true;
        }

        protected override void AssignArguments(Flow flow, string data)
        {
            flow.SetValue(state, data);
        }
    }
}

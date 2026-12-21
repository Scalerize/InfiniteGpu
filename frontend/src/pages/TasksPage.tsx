import { SubtaskList } from "../features/provider/components/SubtaskList";
import { WorkspacePage } from "../shared/components/WorkspacePage";

export const TasksPage = () => (
  <WorkspacePage
    title="Provider Tasks"
    description="Follow your device’s assignments, progress and earnings."
  >
    <SubtaskList />
  </WorkspacePage>
);

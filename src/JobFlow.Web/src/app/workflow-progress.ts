import { Component, computed, input } from '@angular/core';
import type { Row } from './workspace-sections';
import { runStatusLabels, workspaceTime } from './workspace-format';

@Component({
  selector: 'app-workflow-progress',
  templateUrl: './workflow-progress.html',
  styleUrl: './workflow-progress.css',
})
export class WorkflowProgress {
  readonly records = input<Row[]>();
  readonly profile = input.required<string>();
  readonly compact = input(false);
  readonly rows = computed(() => {
    const rows = (this.records() ?? []).filter(row => row['candidateProfileId'] === this.profile())
      .sort((a, b) => String(b['searchStartedAt'] ?? '').localeCompare(String(a['searchStartedAt'] ?? '')));
    if (!this.compact()) return rows;
    const active = rows.filter(row => row['queueActive'] || row['searchQueued'] || row['searchStatus'] === 'Running');
    return active.length ? active : rows.slice(0, 1);
  });
  readonly runLabels = runStatusLabels;
  readonly time = workspaceTime;
  readonly stageLabels: Record<string, string> = {
    Discovery: 'Поиск вакансий', SavedVacancies: 'Загрузка сохранённых вакансий',
    Evaluation: 'Оценка вакансии', CoverLetter: 'Сопроводительное письмо',
    Preparation: 'Резюме', Mail: 'Проверка почты', Submission: 'Отправка отклика',
  };
}

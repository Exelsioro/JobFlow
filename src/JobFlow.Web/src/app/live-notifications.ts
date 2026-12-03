import { Component, HostListener, OnDestroy, OnInit, computed, signal } from '@angular/core';
import { requestApi } from './workspace-api';
import { runStatusLabels } from './workspace-format';

type FeedEvent = {
  eventType: string | null;
  title: string;
  message: string;
  createdAt: string;
  runStatus: string | null;
  feedbackId: string | null;
};

type FeedPage = { events: FeedEvent[]; nextCursor: number; hasMore: boolean };
const visibleEvents = new Set(['WorkflowFinished', 'IntegrationFinished', 'Rejection', 'Invitation']);

@Component({
  selector: 'app-live-notifications',
  template: `
    @if (pending(); as notice) {
      <section class="live-notice" aria-label="Новые уведомления JobFlow">
        <div role="status" aria-atomic="true">
          <strong>{{ headline() }}</strong>
          <p>{{ detail() }}</p>
        </div>
        <div class="notice-actions">
          <a [href]="destination()" (click)="dismiss()">Открыть</a>
          <button type="button" class="secondary" (click)="dismiss()">Скрыть</button>
        </div>
      </section>
    }
  `,
  styles: `
    .live-notice {
      position: fixed;
      z-index: 20;
      inset-inline-end: max(16px, env(safe-area-inset-right));
      inset-block-end: max(16px, env(safe-area-inset-bottom));
      width: min(390px, calc(100% - 32px));
      padding: 16px;
      border-radius: 12px;
      background: var(--surface);
      color: var(--ink);
      box-shadow: 0 8px 26px light-dark(#17292338, #0009);
      overflow-wrap: anywhere;
    }
    p { margin: 4px 0 12px; color: var(--muted); }
    .notice-actions { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; }
    a { color: var(--accent); font-weight: 650; padding: 8px 4px; }
  `,
})
export class LiveNotifications implements OnInit, OnDestroy {
  readonly pending = signal<{ count: number; latest: FeedEvent } | null>(null);
  readonly headline = computed(() => {
    const notice = this.pending();
    if (!notice) return '';
    if (notice.count > 1) return 'Новых уведомлений: ' + notice.count;
    return this.eventTitle(notice.latest);
  });
  readonly detail = computed(() => {
    const notice = this.pending();
    if (!notice) return '';
    const event = notice.latest;
    const description = event.feedbackId ? event.message : runStatusLabels[event.runStatus ?? ''] ?? '';
    return notice.count > 1 ? 'Последнее: ' + this.eventTitle(event) : description;
  });
  readonly destination = computed(() => {
    const notice = this.pending();
    return notice?.count === 1 && notice.latest.feedbackId
      ? '#feedback?record=' + encodeURIComponent(notice.latest.feedbackId) + '&action=message'
      : '#notifications';
  });

  private readonly originalTitle = document.title;
  private readonly openedAt = Date.now();
  private cursor = 0;
  private timer?: ReturnType<typeof setInterval>;
  private request?: AbortController;

  ngOnInit() {
    void this.poll();
    this.timer = setInterval(() => void this.poll(), 15000);
  }

  ngOnDestroy() {
    clearInterval(this.timer);
    this.request?.abort();
    this.dismiss();
  }

  @HostListener('document:visibilitychange')
  onVisibilityChange() {
    if (!document.hidden) void this.poll();
  }

  dismiss() {
    this.pending.set(null);
    document.title = this.originalTitle;
  }

  private eventTitle(event: FeedEvent) {
    if (event.eventType === 'Rejection') return 'Получен отказ';
    if (event.eventType === 'Invitation') return 'Приглашение на собеседование';
    return event.title;
  }

  private async poll() {
    if (this.request) return;
    const request = new AbortController();
    this.request = request;
    const timeout = setTimeout(() => request.abort(), 12000);
    try {
      let page: FeedPage;
      do {
        page = await requestApi('notifications/feed?after=' + this.cursor + '&limit=100', 'GET', undefined, request.signal);
        if (request.signal.aborted) return;
        const fresh = page.events.filter(event => {
          const utc = /(?:Z|[+-]\d\d:\d\d)$/.test(event.createdAt) ? event.createdAt : event.createdAt + 'Z';
          return visibleEvents.has(event.eventType ?? '') && Date.parse(utc) >= this.openedAt;
        });
        const latest = fresh.at(-1);
        if (latest) {
          const count = (this.pending()?.count ?? 0) + fresh.length;
          this.pending.set({ count, latest });
          document.title = '(' + count + ') ' + this.originalTitle;
        }
        this.cursor = page.nextCursor;
      } while (page.hasMore);
    } catch {
      // Keep the last cursor; the next poll or return to the tab retries the feed.
    } finally {
      clearTimeout(timeout);
      this.request = undefined;
    }
  }
}

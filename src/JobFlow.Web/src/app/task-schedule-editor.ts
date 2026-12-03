import { Component, EventEmitter, Input, Output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { type Row } from './workspace-sections';

const days = [
  {id:1,label:'Пн'}, {id:2,label:'Вт'}, {id:3,label:'Ср'}, {id:4,label:'Чт'},
  {id:5,label:'Пт'}, {id:6,label:'Сб'}, {id:0,label:'Вс'}
];
export const taskKinds:Record<string,string> = {
  HealthCheck:'Проверка базы данных', BrowserDryRun:'Тест браузера', Integration:'Проверка источника',
  Workflow:'Запуск workflow', PrepareApplication:'Подготовка отклика'
};
function selectedDays(task:Row) {
  const ids=String(task['daysOfWeek']??'').split(',').map(v=>v.trim());
  return days.filter(day=>ids.includes(String(day.id)));
}
export function scheduleDescription(task:Row):string {
  if(task['scheduleKind']==='interval'){
    const n=task['intervalMinutes'];
    if(!Number.isInteger(n)||n<1||n>525600)return 'Укажите интервал от 1 до 525 600 минут.';
    const hours=Math.floor(n/60), minutes=n%60;
    return 'Каждые '+[hours&&hours+' ч',minutes&&minutes+' мин'].filter(Boolean).join(' ');
  }
  const selected=selectedDays(task);
  if(task['scheduleKind']==='weekly'&&!selected.length)return 'Выберите хотя бы один день недели.';
  const when=task['scheduleKind']==='daily'||selected.length===7?'Ежедневно':
    selected.map(d=>d.id).join(',')==='1,2,3,4,5'?'По будням':selected.map(d=>d.label).join(', ');
  return task['localTime']&&task['timeZone']?when+' в '+task['localTime']+' · '+task['timeZone']:'Укажите время и часовой пояс.';
}
@Component({
  selector:'app-task-schedule-editor', standalone:true, imports:[FormsModule],
  templateUrl:'./task-schedule-editor.html', styleUrl:'./task-schedule-editor.css'
})
export class TaskScheduleEditor {
  @Input({required:true}) task!:Row;
  @Input({required:true}) records!:Record<string,Row[]>;
  @Input() busy=false;
  @Output() saved=new EventEmitter<void>();
  @Output() cancelled=new EventEmitter<void>();
  readonly days=days;
  readonly kinds=taskKinds;
  readonly scheduleDescription=scheduleDescription;
  readonly modes=[{key:'interval',label:'Через интервал'},{key:'daily',label:'Ежедневно'},{key:'weekly',label:'По дням недели'}];
  readonly localZone=Intl.DateTimeFormat().resolvedOptions().timeZone;
  get timeoutMax(){return ['Workflow','PrepareApplication'].includes(this.task['kind'])?21600:900;}
  get integrations(){return (this.records['integrations']??[]).filter(i=>i['candidateProfileId']===this.task['candidateProfileId']);}
  get workflowName(){return this.records['workflows']?.find(w=>w['id']===this.task['workflowDefinitionId'])?.['name'];}
  get validZone(){
    try {new Intl.DateTimeFormat('ru',{timeZone:this.task['timeZone']||'invalid'});return true;} catch{return false;}
  }
  hasDay(id:number){return selectedDays(this.task).some(day=>day.id===id);}
  toggleDay(id:number){
    const ids=new Set(selectedDays(this.task).map(day=>day.id));
    if(ids.has(id))ids.delete(id);else ids.add(id);
    this.task['daysOfWeek']=days.filter(day=>ids.has(day.id)).map(day=>day.id).join(',');
  }
  valid(formValid:boolean|null){
    return formValid && !this.busy && (this.task['scheduleKind']!=='weekly'||selectedDays(this.task).length>0) &&
      (this.task['scheduleKind']==='interval'||this.validZone) &&
      (this.task['scheduleKind']!=='interval'||Number.isInteger(this.task['intervalMinutes'])) &&
      Number.isInteger(this.task['timeoutSeconds']) && Number.isInteger(this.task['maxRetries']);
  }
  submit(valid:boolean|null){
    if(!this.valid(valid))return;
    // The API validates these values even in modes that do not use them.
    if(this.task['scheduleKind']==='interval'){
      if(!this.task['localTime'])this.task['localTime']='09:00';
      if(!this.validZone)this.task['timeZone']=this.localZone;
    }else if(!Number.isInteger(this.task['intervalMinutes'])||this.task['intervalMinutes']<1||this.task['intervalMinutes']>525600){
      this.task['intervalMinutes']=60;
    }
    if(this.task['kind']!=='Integration'&&!this.task['id'])this.task['integrationId']=null;
    this.saved.emit();
  }
}

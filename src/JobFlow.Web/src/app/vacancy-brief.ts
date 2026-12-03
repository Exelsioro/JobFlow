interface VacancySource {
  title?: string; description?: string; requiredSkills?: string; location?: string;
  workMode?: string; level?: string; salaryMax?: number; currency?: string;
}

// Headings delimit source excerpts; never fill gaps with the candidate's assessment.
const headings = {
  tasks: /^(?:(?:(?:ваши|ключевые|основные) )?(?:задачи|обязанности)|чем (?:вам )?(?:предстоит|прид[её]тся) заниматься|что предстоит делать|вы будете|(?:key |your |main )?responsibilities|what you(?:’|')ll do|what you will do)$/i,
  skills: /^(?:навыки|ключевые навыки|(?:наш |технологический )?стек(?: технологий)?|технологии|tech(?:nology)? stack|skills|technologies)$/i,
  requirements: /^(?:требования|нам важно|мы ожидаем|что мы жд[её]м|(?:must-have |minimum |basic )?requirements|qualifications|what you(?:’|')ll bring)$/i,
  description: /^(?:описание(?: вакансии)?|о вакансии|about the (?:job|role)|job description)$/i,
  conditions: /^(?:условия|мы предлагаем|что мы предлагаем|benefits|what we offer)$/i,
};
const metadata = {
  location: /^(?:страна|город|локация|место работы|location|country)$/i,
  mode: /^(?:формат(?: работы)?|work (?:mode|format)|workplace type)$/i,
  salary: /^(?:зарплата|заработная плата|оклад|salary|compensation)$/i,
  level: /^(?:грейд|уровень|seniority|level)$/i,
};
type Section = keyof typeof headings;
type Field = keyof typeof metadata;
const footer = /^(?:похожие вакансии|другие вакансии|все вакансии компании|задайте вопрос работодателю|similar jobs|people also viewed)$/i;
const navigation = /^(?:hirehi|сервисы|резюме и профиль|создать резюме|поиск работы|войти с паролем|загрузить резюме|откликнуться|sign in|join now)$/i;
const money = /(?:[$€£₽]\s*\d|\d[\d\s.,–—-]*\s*(?:₽|руб|USD|EUR|RUB|BYN|PLN|GBP|[$€£]))/i;
const benchmark = /рынок|по рынку|market (?:rate|average|estimate)|бонус за рекомендацию/i;
const unique = (values: string[]) => [...new Map(values.filter(Boolean).map(value => [value.toLowerCase(), value])).values()];

export function vacancyBrief(v: VacancySource) {
  const lines = (v.description || '').replace(/<(?:br\s*\/?|\/(?:p|li|div|h[1-6]))>/gi, '\n')
    .replace(/<\/?[a-z][^>]*>/gi, '').replace(/&nbsp;|\u00a0/gi, ' ').replace(/&amp;/gi, '&')
    .replace(/[\u200b-\u200d\ufeff]/g, '').split(/\r?\n/).map(s => s.trim().replace(/^[•●▪]\s*/, '')).filter(Boolean);
  const sections: Record<Section, string[]> = { tasks: [], skills: [], requirements: [], description: [], conditions: [] };
  const fields: Partial<Record<Field, string>> = {};
  let section: Section | undefined;
  let pending: Field | undefined;
  const body: string[] = [];
  for (const line of lines) {
    if (footer.test(line) || (line.toLowerCase() === 'компания' && section)) break;
    body.push(line);
    const colon = line.indexOf(':');
    const label = (colon < 0 ? line : line.slice(0, colon)).trim().replace(/[?？]$/, '');
    const inline = colon < 0 ? '' : line.slice(colon + 1).trim();
    const field = (Object.keys(metadata) as Field[]).find(key => metadata[key].test(label));
    const heading = (Object.keys(headings) as Section[]).find(key => headings[key].test(label));
    if (field) {
      section = undefined;
      pending = inline ? undefined : field;
      if (inline) fields[field] ??= inline;
    } else if (heading) {
      section = heading;
      pending = undefined;
      if (inline) sections[heading].push(inline);
    } else if (pending) {
      if (line.length <= 180 && !navigation.test(line) && !/рынок|по рынку|мэтч/i.test(line)) fields[pending] ??= line;
      pending = undefined;
    } else if (section) {
      if (line.endsWith(':') || navigation.test(line)) section = undefined;
      else sections[section].push(line);
    }
  }

  const titleIndex = body.findIndex(line => line.toLowerCase() === v.title?.trim().toLowerCase());
  const headerPay = titleIndex < 0 ? '' : body[titleIndex + 1] || '';
  const statedPay = body.find(line => money.test(line) && /(?:salary|remuneration|оклад|зарплат|заработная плата)/i.test(line)
    && !benchmark.test(line) && line.length < 180);
  const salary = statedPay || (fields.salary && !benchmark.test(fields.salary) ? fields.salary : '') ||
    (money.test(headerPay) && !benchmark.test(headerPay) ? headerPay : '') ||
    (v.salaryMax != null ? 'до ' + v.salaryMax.toLocaleString('ru-RU') + (v.currency ? ' ' + v.currency : '') : '');
  const skills = unique([v.requiredSkills || '', ...sections.skills].flatMap(line => line.split(/[,;\n]/).map(s => s.trim())));
  const cleanDescription = sections.description.length ? sections.description :
    (!body.some(line => navigation.test(line)) && !Object.keys(fields).length && !Object.values(sections).some(s => s.length)
      ? body.filter(line => line.toLowerCase() !== v.title?.toLowerCase()) : []);
  // HH snapshots put the address between the pay line and the employment/schedule line.
  const schedule = titleIndex >= 0 ? body[titleIndex + 3] || '' : '';
  const hasJobHeader = /занятость|график|рабочие часы/i.test(schedule) && (money.test(headerPay) || /уровень дохода/i.test(headerPay));
  const headerMode = hasJobHeader ? schedule.split('·').map(s => s.trim()).find(s => /удал[её]н|гибрид|на месте работодателя|в офисе/i.test(s)) : '';
  return {
    location: unique([v.location?.trim() || '', fields.location || '']).join(' · ') || (hasJobHeader ? body[titleIndex + 2] : ''),
    mode: v.workMode || fields.mode || headerMode, level: v.level || fields.level, salary,
    skills: skills.slice(0, 24), tasks: unique(sections.tasks).slice(0, 5),
    requirements: unique(sections.requirements).slice(0, 3),
    overview: (cleanDescription[0] || '').slice(0, 550) + (cleanDescription[0]?.length > 550 ? '…' : ''),
  };
}

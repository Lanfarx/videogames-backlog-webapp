import React, { ReactNode, useMemo, useState } from 'react';
import { DayValue } from '../../store/services/gamesService';

interface PlayHeatmapProps {
    data: DayValue[];
    title: string;
    icon?: ReactNode;
}

const DAY_MS = 86_400_000;
const WEEKS = 53;
const CELL = 13;
const GAP = 3;
const LEVELS = [0.25, 0.5, 0.75, 1];

// Griglia degli ultimi 12 mesi (stile GitHub): una colonna per settimana, da lunedì a domenica, in date UTC come quelle del server
export default function PlayHeatmap({ data, title, icon }: PlayHeatmapProps) {
    const [hoveredDate, setHoveredDate] = useState<string | null>(null);
    const [pinnedDate, setPinnedDate] = useState<string | null>(null);

    const { weeks, max, total, byDate, latestDate } = useMemo(() => {
        const dayMap = new Map(data.map(d => [d.date, d]));
        const today = Math.floor(Date.now() / DAY_MS) * DAY_MS;
        const mondayOffset = (new Date(today).getUTCDay() + 6) % 7;
        const start = today - mondayOffset * DAY_MS - (WEEKS - 1) * 7 * DAY_MS;
        const columns = Array.from({ length: WEEKS }, (_, w) =>
            Array.from({ length: 7 }, (_, d) => {
                const time = start + (w * 7 + d) * DAY_MS;
                const date = new Date(time).toISOString().slice(0, 10);
                return { date, time, value: time > today ? null : dayMap.get(date)?.value ?? 0 };
            }));
        return {
            weeks: columns,
            max: Math.max(...data.map(d => d.value), 1),
            total: data.length,
            byDate: dayMap,
            latestDate: data.length > 0 ? data[data.length - 1].date : null,
        };
    }, [data]);

    const activeDate = hoveredDate ?? pinnedDate ?? latestDate;
    const activeDay = activeDate ? byDate.get(activeDate) : undefined;
    const activeHours = activeDay?.value ?? 0;
    const detailModeLabel = hoveredDate
        ? 'Dettaglio giorno'
        : pinnedDate
            ? 'Giorno fissato'
            : 'Ultimo giorno registrato';

    return (
        <div className="bg-primary-bg p-6 rounded-lg shadow-sm border border-border-color hover:shadow-lg hover:border-accent-primary/30 transition-all duration-300">
            <div className="flex items-center justify-between mb-4">
                <h2 className="text-xl font-bold text-text-primary font-['Montserrat'] flex items-center">
                    {icon}
                    {title}
                </h2>
                <span className="text-sm text-text-secondary">{total} giorni giocati</span>
            </div>
            <div className="flex flex-col xl:flex-row xl:items-stretch gap-6">
                <div className="overflow-x-auto pb-1">
                    <div
                        className="flex w-max"
                        style={{ gap: GAP }}
                        role="img"
                        aria-label={`${title}: ${total} giorni giocati negli ultimi 12 mesi`}
                        onMouseLeave={() => setHoveredDate(null)}
                    >
                        {weeks.map((week, w) => (
                            <div key={w} className="flex flex-col" style={{ gap: GAP }}>
                                {week.map(day => {
                                    if (day.value === null) {
                                        return <div key={day.date} style={{ width: CELL, height: CELL }} />;
                                    }
                                    const isActive = day.date === activeDate;
                                    const label = `${new Date(day.time).toLocaleDateString('it-IT', { timeZone: 'UTC' })}: ${day.value} ${day.value === 1 ? 'ora' : 'ore'}`;
                                    return (
                                        <button
                                            key={day.date}
                                            type="button"
                                            title={label}
                                            aria-label={label}
                                            onMouseEnter={() => setHoveredDate(day.date)}
                                            onFocus={() => setHoveredDate(day.date)}
                                            onBlur={() => setHoveredDate(prev => (prev === day.date ? null : prev))}
                                            onClick={() => setPinnedDate(prev => (prev === day.date ? null : day.date))}
                                            className={`block rounded-sm transition-transform focus:outline-none ${day.value ? 'bg-accent-primary' : 'bg-tertiary-bg'} ${isActive ? 'ring-2 ring-text-primary scale-110' : ''}`}
                                            style={{ width: CELL, height: CELL, opacity: day.value ? LEVELS[Math.min(3, Math.ceil((day.value / max) * 4) - 1)] : 1 }}
                                        />
                                    );
                                })}
                            </div>
                        ))}
                    </div>
                </div>

                <div className="xl:flex-1 xl:min-w-[260px] xl:border-l xl:border-border-color xl:pl-6 flex flex-col justify-center">
                    {activeDate ? (
                        <div className="space-y-3">
                            <div className="flex items-center justify-between gap-2">
                                <span className="text-xs uppercase tracking-wider text-text-secondary font-medium">{detailModeLabel}</span>
                                {pinnedDate && (
                                    <button
                                        type="button"
                                        onClick={() => setPinnedDate(null)}
                                        className="text-xs text-accent-primary hover:underline"
                                    >
                                        Sblocca
                                    </button>
                                )}
                            </div>
                            <div>
                                <div className="text-sm font-semibold text-text-primary capitalize">
                                    {new Date(`${activeDate}T00:00:00Z`).toLocaleDateString('it-IT', {
                                        day: 'numeric',
                                        month: 'long',
                                        year: 'numeric',
                                        timeZone: 'UTC',
                                    })}
                                </div>
                                <div className="text-sm text-accent-primary font-medium">
                                    {activeHours === 0
                                        ? 'Nessuna ora registrata'
                                        : `${activeHours} ${activeHours === 1 ? 'ora registrata' : 'ore registrate'}`}
                                </div>
                            </div>
                            {activeDay && activeDay.topGames.length > 0 && (
                                <ul className="space-y-1.5 pt-2 border-t border-border-color">
                                    {activeDay.topGames.map(game => (
                                        <li key={game.title} className="flex items-center justify-between gap-3 text-sm">
                                            <span className="text-text-primary truncate">{game.title}</span>
                                            <span className="text-text-secondary font-medium shrink-0">{game.hours}h</span>
                                        </li>
                                    ))}
                                    {activeDay.otherGamesCount > 0 && (
                                        <li className="text-xs text-text-secondary pt-0.5">
                                            + {activeDay.otherGamesCount === 1 ? 'altro 1 gioco' : `altri ${activeDay.otherGamesCount} giochi`}
                                        </li>
                                    )}
                                </ul>
                            )}
                        </div>
                    ) : (
                        <p className="text-sm text-text-secondary">
                            I giorni giocati compariranno dopo la prossima sincronizzazione o aggiornamento delle ore.
                        </p>
                    )}
                </div>
            </div>
        </div>
    );
}

import { useState } from 'react';

const PREVIEW_LIMIT = 3;

export default function BulkAddedTitles({ titles }: { titles: string[] }) {
  const [expanded, setExpanded] = useState(false);
  const hasMore = titles.length > PREVIEW_LIMIT;
  const shown = expanded || !hasMore ? titles : titles.slice(0, PREVIEW_LIMIT);

  return (
    <div className="text-xs text-text-secondary mt-0.5 break-words">
      <span>{shown.join(', ')}</span>
      {hasMore && (
        <button
          type="button"
          onClick={e => {
            e.stopPropagation();
            setExpanded(v => !v);
          }}
          className="ml-1.5 text-accent-primary hover:underline font-medium"
        >
          {expanded ? 'Mostra meno' : `+ altri ${titles.length - PREVIEW_LIMIT}`}
        </button>
      )}
    </div>
  );
}

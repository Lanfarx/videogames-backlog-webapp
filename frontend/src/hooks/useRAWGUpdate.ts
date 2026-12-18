import { useState, useCallback } from 'react';
import { Game } from '../types/game';
import { searchGames, getGameDetails } from '../store/services/rawgService';
import { findMatchingGame } from '../utils/gameMatchingUtils';

const isValidText = (value?: string | null): value is string =>
  Boolean(value && value.trim() && value !== 'Sconosciuto');

const isValidCover = (url?: string | null): url is string =>
  Boolean(url && url.trim() && !url.startsWith('/placeholder.svg'));

export function hasMissingData(game: Game): boolean {
  return !isValidText(game.Developer) ||
         !isValidText(game.Publisher) ||
         !game.Genres?.length ||
         !game.ReleaseYear ||
         !game.Metacritic;
}

export function useRAWGUpdate(game: Game, onEditInfo?: (updatedGame: Partial<Game>) => void) {
  const [isUpdating, setIsUpdating] = useState(false);

  const updateFromRAWG = useCallback(async () => {
    if (!onEditInfo) return false;

    setIsUpdating(true);
    try {
      const searchResults = await searchGames(game.Title);
      const bestMatch = searchResults.results?.length
        ? findMatchingGame(searchResults.results, game.Title)
        : undefined;
      if (!bestMatch) return false;

      const gameDetails = await getGameDetails(bestMatch.id.toString());
      if (!gameDetails) return false;

      const updateData: Partial<Game> = {
        CoverImage: isValidCover(game.CoverImage)
          ? game.CoverImage
          : (isValidCover(gameDetails.CoverImage) ? gameDetails.CoverImage : game.CoverImage),
        Developer: isValidText(game.Developer) ? game.Developer : (gameDetails.Developer || game.Developer),
        Publisher: isValidText(game.Publisher) ? game.Publisher : (gameDetails.Publisher || game.Publisher),
        ReleaseYear: game.ReleaseYear > 0 ? game.ReleaseYear : (gameDetails.ReleaseYear || game.ReleaseYear),
        Genres: game.Genres?.length ? game.Genres : (gameDetails.Genres || game.Genres),
        Metacritic: (game.Metacritic && game.Metacritic > 0)
          ? game.Metacritic
          : ((gameDetails.Metacritic && gameDetails.Metacritic > 0) ? gameDetails.Metacritic : game.Metacritic),
      };

      onEditInfo(updateData);
      return true;
    } catch (error) {
      console.error('Errore durante l\'aggiornamento da RAWG:', error);
      throw error;
    } finally {
      setIsUpdating(false);
    }
  }, [game, onEditInfo]);

  return {
    isUpdating,
    updateFromRAWG,
    missingData: hasMissingData(game)
  };
}

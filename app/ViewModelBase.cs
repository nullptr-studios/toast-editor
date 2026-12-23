/**
 * @file ViewModelBase.cs
 * @author Xein
 * @date 12 May 2026
 * @brief Base class of the editor's view models.
 * @ingroup editor_app
 */

using CommunityToolkit.Mvvm.ComponentModel;

namespace editor;

/**
 * @brief Empty ObservableObject; deriving from it is what makes ViewLocator pick a view for a view model
 * @ingroup editor_app
 */
public abstract class ViewModelBase : ObservableObject { }
